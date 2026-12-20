# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, parallel capability to the catalog/basket/order flow. All Maxio interactions are
built against `maxio-spec/maxio/openapi.yaml` (the authoritative contract): `BasicAuth` with the
API key as username and `x` as password, `/product_families/handle:{handle}/products.json` for
plan discovery, `/customers/lookup.json` + `/customers.json` for idempotent customer creation,
`/subscriptions/lookup.json` + `/subscriptions.json` for idempotent enrollment, and
`current_period_ends_at` for the next billing date.

### Endpoints (JWT bearer required)

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/subscription-plans` | Plans (product + price point) in the configured product family |
| POST | `/api/subscriptions` | Subscribe with `{ "planHandle": "eshop-pro" }`; 201 on create, 200 with `created: false` on repeat |
| GET | `/api/my-subscriptions` | The caller's subscriptions as recorded in Maxio |

The caller's identity comes from the JWT's `ClaimTypes.Name`; a Maxio customer reference and a
per-plan subscription reference are derived from the normalized login name, so a repeated
request (or a double-click) returns the existing Maxio subscription instead of creating another.
When a product exposes more than one price point, subscribing by `planHandle` selects the
product's default price point. Missing or invalid `Maxio` settings produce a 503 response.

### Configuration

Settings are bound from the `Maxio` section only; no values are stored in this repository:

- `Maxio:ApiKey` — set from `MAXIO_API_KEY`
- `Maxio:Subdomain` — set from `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` — set from `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` — optional; when set, used verbatim instead of the spec's
  `https://{site}.chargify.com` server template

Load the secrets into this project's user-secrets store before running locally, e.g.
`dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"` from this directory (and equivalently
for the other two keys). In deployed environments supply the same keys via configuration.

### Quick verification

Run the API with `UseOnlyInMemoryDatabase=true` and `DOTNET_ROLL_FORWARD=Major`, then obtain a
token from `POST /api/authenticate` (seeded users are in `AppIdentityDbContextSeed`) and call
the three endpoints with `Authorization: Bearer <token>`. `POST /api/subscriptions` twice for
the same plan and confirm the second response has `created: false` and the same subscription id.

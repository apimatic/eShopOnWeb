# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

PublicApi exposes an additive recurring-subscription capability backed by Maxio
Advanced Billing. It does not replace the existing catalog/basket/order flow.

All endpoints require a JWT bearer token (`POST /api/authenticate`).

| Endpoint | Description |
| --- | --- |
| `GET /api/subscription-plans` | Lists plans in the configured Maxio product family. |
| `POST /api/subscriptions` | Subscribes the caller. Body: `{ "planHandle": "..." }` (optional; defaults to the highest-priced plan). Returns `201` when created and `200` when the subscription already existed. |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions from Maxio. |

### Configuration

Settings are bound from the `Maxio:` configuration section:

- `Maxio:ApiKey` (from `MAXIO_API_KEY`)
- `Maxio:Subdomain` (from `MAXIO_SITE_SUBDOMAIN`)
- `Maxio:ProductFamilyHandle` (from `MAXIO_DEFAULT_PRODUCT_FAMILY`)
- `Maxio:BaseUrl` (optional; used verbatim instead of `https://{subdomain}.chargify.com`)

For local development, load the values into the PublicApi user-secrets store so
no secrets are written to the repository. At runtime, `MAXIO_API_KEY`,
`MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` are also mapped onto
the same `Maxio:` keys when present, so the build can run outside Development
without user-secrets:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Behavior notes

- Maxio is the system of record; no billing state is duplicated in the
  eShopOnWeb database.
- The Maxio customer reference is derived from the authenticated user's id.
  Subscription references are derived from user id + plan handle. A per-user
  lock stripe plus lookup-before-create makes double-clicks and retries
  idempotent.
- Plans that require a payment method are excluded from the plan list because
  this integration enrolls without card capture. Cardless plans use
  `remittance` (Relationship Invoicing) or `invoice` (legacy) collection based
  on the site's configuration.
- With `UseOnlyInMemoryDatabase=true`, the Identity user id changes on restart,
  so subscriptions created in a previous run are not associated with the new
  in-memory user. Use the SQL-backed Identity database for persistence.


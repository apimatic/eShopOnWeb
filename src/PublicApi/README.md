# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive subscription capability runs alongside the existing one-time catalog/basket/order flow.
Maxio is the billing system of record: plans, customers and subscriptions are read from and written
to Maxio; nothing about the catalog is duplicated in eShopOnWeb.

All three endpoints are JWT-authenticated and derive the caller's identity from the token:

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Available plans in the configured Maxio product family (handle, name, price, billing interval) |
| `POST` | `/api/subscriptions` | Subscribe the caller to one plan: `{ "planHandle": "..." }` |
| `GET` | `/api/my-subscriptions` | The caller's Maxio subscriptions, including plan, price, state and next billing date |

`POST` returns `201 Created` with `created: true` for a new subscription, and `200 OK` with
`created: false` when a repeated request re-reads the existing subscription. Plans are identified
only by their stable API handles; Maxio numeric IDs are never used or stored by this integration.

### Idempotency

Both the Maxio customer and the subscription carry deterministic references derived from the
signed-in user name and the plan handle. Before writing, the API looks up those references;
Maxio's uniqueness constraint on references catches a concurrent double-click, after which the
API re-reads the original record rather than creating a duplicate. No payment profile is required:
subscriptions are enrolled with Maxio's invoice payment collection method (the seeded plans are
not card-gated), so there is no card capture or 3-DS step.

### Configuration

Settings are bound from the `Maxio` configuration section using these exact keys:

| Configuration key | Environment variable | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | — | no; when set, used verbatim instead of `https://{subdomain}.chargify.com` |

Secrets are never committed. In development, copy them from the environment into .NET
user-secrets (which live outside the repository):

```bash
cd src/PublicApi
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY"
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY"
# Optional: dotnet user-secrets set 'Maxio:BaseUrl' '<full-api-base-url>'
```

### Running and verifying locally

```bash
# This machine has .NET 10 SDK only; the repo targets net8.0.
export DOTNET_ROLL_FORWARD=Major
# No SQL Server LocalDB here:
export UseOnlyInMemoryDatabase=true
dotnet run --project src/PublicApi/PublicApi.csproj --urls 'https://localhost:52383;http://localhost:52384'
```

Get a JWT from this host's own authenticate endpoint (the Web host's cookie is not accepted),
then call the subscription endpoints:

```bash
curl -k -X POST https://localhost:52383/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"<user>","password":"<password>"}'
# Copy token from the response, then:
curl -k https://localhost:52383/api/subscription-plans -H 'Authorization: Bearer <token>'
curl -k -X POST https://localhost:52383/api/subscriptions \
  -H 'Authorization: Bearer <token>' -H 'Content-Type: application/json' \
  -d '{"planHandle":"<handle-from-plans>"}'
curl -k https://localhost:52383/api/my-subscriptions -H 'Authorization: Bearer <token>'
```


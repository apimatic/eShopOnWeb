# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing (additive capability)

Plans live in Maxio Advanced Billing, which is the system of record. The
`Maxio` implementation is built strictly against `maxio-spec/maxio/openapi.yaml`
(`POST /customers.json`, `GET /customers/lookup.json`,
`GET /product_families/{product_family_id}/products.json`,
`GET /subscriptions/lookup.json`, `POST /subscriptions.json`, and
`GET /customers/{customer_id}/subscriptions.json`). The one-time catalog /
basket / order flow is unchanged.

### Configuration

Settings are bound from the `Maxio` section using exactly these keys:

| Configuration key | Source environment variable |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | optional verbatim override; when set it replaces the URL derived from the subdomain |

No values are stored in `appsettings*.json` or launch profiles. In development,
load the sandbox credentials into user secrets (values come from the
environment, never from a file in this repository):

```bash
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Startup validation fails fast if the API key, product family handle, or both a
subdomain and base URL are missing. In production, supply the same keys via
`Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle`, and
`Maxio__BaseUrl` environment variables or your configuration provider.

### Endpoints (JWT required)

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Plans in the configured product family, with price, interval and payment-method requirement. |
| `POST` | `/api/subscriptions` | Enrolls the caller. Body: `{ "planHandle": "..." }`; if omitted the highest-priced plan that needs no payment method is used. Repeating the same request returns the existing subscription with `created: false`. |
| `GET` | `/api/my-subscriptions` | Subscriptions belonging to the caller, including state, price, currency and `nextBillingAt` (`current_period_ends_at` in the Maxio spec). |

Identity comes from the bearer token: the JWT user name is resolved to the
eShopOnWeb user id, which becomes the deterministic Maxio customer reference
(`eshop-user:{userId}`). The subscription reference is
`eshop-user:{userId}:{planHandle}`; the client checks Maxio by reference before
creating anything, so double-clicks do not create duplicate customers or
subscriptions. Enrollment uses the spec's `remittance` collection method, so no
card capture or 3-DS step is involved. Plans that require a payment method are
rejected with HTTP 400 rather than silently attempting a charge.

### Local verification

On this machine the .NET 10 SDK can roll forward from the pinned 8.0 SDK and the
in-memory database avoids the missing SQL LocalDB:

```bash
DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development \
UseOnlyInMemoryDatabase=true \
ASPNETCORE_URLS="https://localhost:52663;http://localhost:52664" \
dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile
```

Then obtain a bearer token from `POST /api/authenticate` with a seeded user
(e.g. `demouser@microsoft.com` / `Pass@word1` from `AuthorizationConstants`) and
call the three routes with `Authorization: Bearer <token>`. Swagger UI is at
`/swagger`. The seeded demo catalog currently includes the handles `eshop-pro`
and `basic-plan`; use the handles returned by `/api/subscription-plans` rather
than numeric ids, because Maxio reassigns ids on re-seed.

Run the contract and idempotency tests with:

```bash
dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj --filter FullyQualifiedName~Maxio
```

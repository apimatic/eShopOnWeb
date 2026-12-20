# Maxio subscription billing — verification guide

The cart/checkout flow is unchanged. This adds three JWT-authenticated endpoints on `PublicApi`:

| Endpoint | What it does |
| --- | --- |
| `GET /api/subscription-plans` | Lists plans and default price points from the configured Maxio product family. `truncated` is `true` if the bounded page walk stopped early. |
| `POST /api/subscriptions` | Ensures a Maxio customer for the token's user, enrolls them in a plan, and returns plan handle, price, state and next billing date. Body `{}` selects the default (highest-priced) plan; `{"planHandle":"..."}` selects another plan from the list. |
| `GET /api/my-subscriptions` | Lists the authenticated user's Maxio subscriptions. |

## 1. Configure credentials (never commit values)

The app binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` and optional `Maxio:BaseUrl`.
Environment variables take precedence; user-secrets are the development fallback.

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

`MAXIO_ENVIRONMENT` selects `US` (default) or `EU`. If `Maxio:BaseUrl` is set it is used verbatim;
otherwise the base URL is derived from `Maxio:Subdomain`. Startup refuses to boot if any required value is blank.

## 2. Build and run

On machines without ASP.NET Core 8 runtime / SQL LocalDB:

```bash
export DOTNET_ROLL_FORWARD=Major
dotnet build eShopOnWeb.sln
export UseOnlyInMemoryDatabase=true
export ASPNETCORE_ENVIRONMENT=Development
export ASPNETCORE_URLS='https://localhost:51963;http://localhost:51964'
dotnet run --project src/PublicApi/PublicApi.csproj --no-build --no-launch-profile
```

Ports must stay inside `APP_PORT_BLOCK_BASE … +APP_PORT_BLOCK_SIZE-1`. Stop the previous instance before starting another.

## 3. Exercise the flow

```bash
TOKEN=$(curl -sk -X POST https://localhost:51963/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c 'import sys,json; print(json.load(sys.stdin)["token"])')

curl -sk https://localhost:51963/api/subscription-plans \
  -H "Authorization: Bearer $TOKEN"

curl -sk -X POST https://localhost:51963/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d '{}'

# repeat the POST: the same subscription is returned, not a second one
curl -sk -X POST https://localhost:51963/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d '{}'

curl -sk https://localhost:51963/api/my-subscriptions \
  -H "Authorization: Bearer $TOKEN"
```

Expected: plans return `200` with handles, prices and one `isDefault: true`; the first POST returns `201`
with `state: active` and a future `nextBillingAt`; the second POST returns the same subscription id;
`my-subscriptions` shows it. Requests without a bearer token return `401`.

## 4. Tests

```bash
DOTNET_ROLL_FORWARD=Major dotnet test tests/UnitTests/UnitTests.csproj
```

The subscription tests stub the SDK's `HttpClient` (no network) and cover request shapes, error mapping,
double-click claims and ambiguous-write reconciliation. The repository's pre-existing FunctionalTests and
PublicApiIntegrationTests failures are unrelated to this capability.

## Notes

- The SDK is a project reference to the installed `maxio-advanced-billing` plugin (`sdk/dotnet/`), not a NuGet
  package; teammates/CI need the plugin installed and may need to re-point that reference.
- Claims are stored in EF Core (`MaxioCustomerClaims`, `MaxioSubscriptionClaims`) with primary keys that
  reject concurrent duplicates. With `UseOnlyInMemoryDatabase=true` they disappear on restart, so
  `SubscribeAsync` also reconciles by the durable Maxio `reference` before creating.
- Maxio rejects automatic card collection without a payment profile even when a plan reports
  `require_credit_card: false`; subscriptions are therefore created with `payment_collection_method: remittance`.

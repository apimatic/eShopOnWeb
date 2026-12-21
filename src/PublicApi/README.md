# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, JWT-authenticated subscription capability. Maxio is the billing system of record;
the existing catalog/basket/order flow is unchanged. All Maxio calls are built against
`maxio-spec/maxio/openapi.yaml` (paths, parameters, payloads, responses, HTTP Basic auth and
server templating).

| Endpoint | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Active products in the configured Maxio product family (cached 60s). |
| `POST /api/subscriptions` | Body `{"planHandle":"<handle>"}`; ensures a Maxio customer, subscribes the shopper, returns plan, price, state and next billing date. Repeating the same request returns the existing subscription (HTTP 200) instead of creating another. |
| `GET /api/my-subscriptions` | Subscriptions held by Maxio for the caller. |

The caller's identity comes only from the JWT (`ClaimTypes.Name`). Maxio customer and
subscription references are deterministic hashes of that identity plus the plan handle; Maxio's
reference uniqueness provides cross-instance idempotency, and an in-process lock serializes
concurrent requests from the same shopper. No subscription state is written to the eShopOnWeb
database.

### Configuration

Settings are read from the `Maxio` configuration section; values are never committed. For local
development, load the supplied environment variables into .NET user-secrets (the values stay in
your user profile, outside the repository):

```bash
dotnet user-secrets set Maxio:ApiKey "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set Maxio:Subdomain "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set Maxio:ProductFamilyHandle "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

| Configuration key | Environment fallback | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Required; HTTP Basic username (password is `x`, per the spec). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Required unless `Maxio:BaseUrl` is set. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Required; the catalog is discovered from Maxio by handle, never by numeric ID. |
| `Maxio:BaseUrl` | – | Optional; when set, used verbatim as the API base address. |
| – | `MAXIO_ENVIRONMENT` | `US` (default) or `EU`, used only to derive the base URL from the subdomain per the spec's server templates. |

### Run and verify

This machine has only the .NET 10 SDK and no LocalDB, so use major roll-forward and the
in-memory database:

```bash
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true
dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
```

Get a JWT from the PublicApi authenticate endpoint (the storefront cookie is not accepted here),
then call the new endpoints with `Authorization: Bearer <token>`:

```bash
BASE=https://localhost:52443
curl -k -H 'Content-Type: application/json' -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' "$BASE/api/authenticate"
# copy the "token" value from the response into $TOKEN
curl -k -H "Authorization: Bearer $TOKEN" "$BASE/api/subscription-plans"
curl -k -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d '{"planHandle":"eshop-pro"}' "$BASE/api/subscriptions"
curl -k -H "Authorization: Bearer $TOKEN" "$BASE/api/my-subscriptions"
```

Plan handles such as `eshop-pro` and `basic-plan` are examples from the demo catalog; the build
does not depend on them and discovers plans from the configured family at runtime.

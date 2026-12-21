# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, parallel capability to the one-time Catalog → Basket → Order flow. Maxio is the
billing system of record; the local `UserSubscriptions` table is only a user/subscription
lookup and idempotency index.

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `GET /api/subscription-plans` | Bearer | Plans from the configured Maxio product family (archived and card-requiring plans excluded) |
| `POST /api/subscriptions` | Bearer | `{ "planHandle": "<handle from plans>" }` — creates or returns the existing subscription |
| `GET /api/my-subscriptions` | Bearer | Current user's subscriptions with plan, price, state and next billing date |

The caller's identity comes from the JWT, never from the request body. The eShopOnWeb username
is mapped to a Maxio customer `reference`; Maxio `uniqueness_token` values are derived
deterministically from that reference and the plan, so double-clicks and retries cannot create
two customers or subscriptions. All Maxio requests are serialized through a four-slot gate to
respect the documented concurrency limit, and every signup is read back from Maxio before it is
returned.

### Configuration

Values are bound from the `Maxio:` configuration section. **Never commit credentials.** Load
them into .NET user-secrets from the environment variables supplied by the sandbox:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

| Setting | Source | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes, unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | optional override | no; when set it is used verbatim instead of deriving `https://{subdomain}.chargify.com` |

`MAXIO_ENVIRONMENT` is informational for this integration: direct Billing API calls use the
site's own host. Set `Maxio:BaseUrl` explicitly for EU hosts or gateway-style deployments.

### Run and verify

```bash
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true
export ASPNETCORE_ENVIRONMENT=Development
export ASPNETCORE_URLS="https://localhost:52743;http://localhost:52744"
dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile
```

Use the API's own JWT endpoint (the storefront cookie does not work here):

```bash
TOKEN=$(curl -sk -X POST https://localhost:52743/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c "import sys,json; print(json.load(sys.stdin)['token'])")

curl -sk https://localhost:52743/api/subscription-plans -H "Authorization: Bearer $TOKEN"
curl -sk -X POST https://localhost:52743/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"planHandle":"<handle from the plans response>"}'
curl -sk https://localhost:52743/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

The first `POST` answers `201` with `created: true`; repeating it answers `200` with
`created: false` and the same subscription id. In-memory mode loses the local mapping on
restart, but `GET /api/my-subscriptions` still resolves the Maxio customer by reference and
returns the live subscription state.

Automated tests (no credentials or live Maxio calls required):

```bash
DOTNET_ROLL_FORWARD=Major dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj
```

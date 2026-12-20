# PublicApi endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional
controller-based approach found in `/Web/Controllers/Api`.

## Maxio subscription billing

An additive, parallel capability to the one-time checkout flow. Maxio Advanced Billing is the system of record;
`maxio-spec/maxio/openapi.yaml` is the contract for every Maxio request. No plan/customer/subscription IDs are
hard-coded — the family is found by handle and plans by their Maxio handles.

### Configuration

Settings are read from the `Maxio` configuration section (never from source control):

| Key | Source | Purpose |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | HTTP Basic username (password is the spec-mandated `x`) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Builds `https://{site}.chargify.com` (or the EU host when `MAXIO_ENVIRONMENT=EU`) |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the family that contains the plans |
| `Maxio:BaseUrl` | `MAXIO_BASE_URL` (optional) | Used verbatim instead of deriving a URL from the subdomain |

Load credentials into user-secrets for local development (values stay outside the repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
# Optional override:
dotnet user-secrets set "Maxio:BaseUrl" "$MAXIO_BASE_URL" --project src/PublicApi
```

The environment variables are also mapped into the `Maxio:` keys at startup, so the same build works in a
container/CI without user-secrets. Missing required settings fail fast at startup.

### Endpoints

All three require a JWT bearer token from `POST /api/authenticate`:

- `GET /api/subscription-plans` — active plans from the configured family (handle, name, price, interval, currency).
- `POST /api/subscriptions` — body `{"productHandle":"<handle>"}`. Returns plan, price, state, next billing date.
  - `201 Created` + `created: true` when a new Maxio subscription was created.
  - `200 OK` + `created: false` when the shopper's existing subscription was returned (double-click / retry safe).
  - `404` for an unknown plan handle, `400` for a missing handle, `401` without a token.
- `GET /api/my-subscriptions` — all Maxio subscriptions tied to the token's user.

The shopper is identified from the JWT's name claim; the client cannot supply another user's identity.
Maxio customers carry the app reference `eshop-onweb:customer:<userKey>`, and subscriptions carry
`eshop-onweb:subscription:<userKey>:<planHandle>`. These references, plus a per-shopper async lock, make the
flow idempotent without inventing an API contract feature the spec does not define. Subscriptions are created
with the spec's `payment_collection_method: remittance` so no card capture is needed.

`GET /api/my-subscriptions` works after a process restart even with the in-memory database, because the
user ↔ subscription association lives in Maxio references rather than in the local database.

### Local verification

```bash
# SDK pinning / no LocalDB on some machines
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true

dotnet run --project src/PublicApi --launch-profile PublicApi

# In another shell, obtain a token (demo password is the repository's sample password)
TOKEN=$(curl -sk -X POST https://localhost:52163/api/authenticate \
  -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c 'import sys,json;print(json.load(sys.stdin)["token"])')

curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:52163/api/subscription-plans
curl -sk -X POST -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"productHandle":"eshop-pro"}' https://localhost:52163/api/subscriptions
curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:52163/api/my-subscriptions
```

The plan handles shown by `GET /api/subscription-plans` are the values to pass to `POST /api/subscriptions`;
they survive sandbox re-seeds even though numeric IDs change.

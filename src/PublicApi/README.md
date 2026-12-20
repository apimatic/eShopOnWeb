# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions (Maxio Advanced Billing)

Recurring subscriptions are an additive capability alongside the existing one-time Catalog → Basket → Order flow. Maxio stays the system of record; PublicApi exposes three JWT-authenticated endpoints:

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/subscription-plans` | Lists subscribeable products in the configured Maxio product family. |
| POST | `/api/subscriptions` | Subscribes the token's user to a plan (`{"planHandle":"<handle>"}`). |
| GET | `/api/my-subscriptions` | Lists the token's user's subscriptions, including state and next billing date. |

The caller's identity comes from the JWT `ClaimTypes.Name` claim (the eShopOnWeb username/email). The storefront cookie does not work on these endpoints; obtain a bearer token from `POST /api/authenticate` first.

### Configuration

Settings are bound from the `Maxio` configuration section using exactly these keys:

| Key | Environment value to copy into the key | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (Basic auth username; password is always `x`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain, used to derive the API host unless `Maxio:BaseUrl` is set. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family containing the plans. |
| `Maxio:BaseUrl` | optional | Absolute API base address override; when set it is used verbatim instead of deriving a host from the subdomain. |

The sandbox credentials arrive as `MAXIO_*` environment variables; those names are **not** .NET configuration keys, so they must be copied into `Maxio:*` (user-secrets locally, or `Maxio__*` environment variables / your secret store in a deployment). For local development, load them into .NET user-secrets (outside the repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Never commit these values. When `Maxio:BaseUrl` is not set, the host is derived from `Maxio:Subdomain` as `https://{subdomain}.chargify.com`, or `https://{subdomain}.ebilling.maxio.com` when `MAXIO_ENVIRONMENT=EU`.

### How subscription creation works

All calls use plain HTTP against the official Advanced Billing API with Basic auth:

1. `GET /product_families/handle:{family}/products.json` lists the plans; numeric Maxio IDs are never used as identifiers, only stable handles.
2. `GET /products/handle/{handle}.json` validates that a requested plan belongs to the configured family.
3. `GET /customers/lookup.json?reference=...` finds the Maxio customer for the eShopOnWeb user; `POST /customers.json` creates it with the same deterministic reference if absent. Maxio enforces customer-reference uniqueness site-wide, and concurrent creates are resolved by re-looking-up the reference.
4. `GET /subscriptions/lookup.json?reference=...` finds an existing subscription; otherwise `POST /subscriptions.json` creates one with `customer_reference`, `product_handle`, a deterministic subscription `reference`, and `payment_collection_method: remittance`. Remittance is required for subscribing without a card on file. If Maxio rejects a concurrent create because the reference is taken, the existing subscription is returned instead.
5. `GET /subscriptions/{id}.json` supplies the amount, state, and next billing date (`current_period_ends_at`, falling back to `next_assessment_at`) reported back to the caller.

POSTing the same user/plan twice therefore never creates a second customer or subscription: the first call returns `201 Created`, the repeat returns `200 OK` with `alreadySubscribed: true`.

### Verify locally

Use the assigned port block and the in-memory database (this machine has no SQL Server LocalDB):

```bash
export DOTNET_ROLL_FORWARD=Major
export ASPNETCORE_ENVIRONMENT=Development
export UseOnlyInMemoryDatabase=true
dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:52063;http://localhost:52064"
```

Then, in another terminal:

```bash
TOKEN=$(curl -sk -H "Content-Type: application/json" \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  https://localhost:52063/api/authenticate | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')

curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:52063/api/subscription-plans
curl -sk -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"planHandle":"eshop-pro"}' https://localhost:52063/api/subscriptions
curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:52063/api/my-subscriptions
```

Inspect the Maxio sandbox directly with `curl -u "$MAXIO_API_KEY:x" "https://${MAXIO_SITE_SUBDOMAIN}.chargify.com/subscriptions/lookup.json?reference=..."`.

### Tests

The subscription tests replace the Maxio client with an in-memory fake, so they need no credentials or network access:

```bash
DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true \
  dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj
```

# Subscription billing with Maxio Advanced Billing

eShopOnWeb's existing catalog/basket/order checkout is unchanged. Recurring
subscriptions are an additive capability exposed by **PublicApi** and backed by
**Maxio Advanced Billing**, which is the billing system of record.

## Endpoints

All endpoints require a PublicApi JWT (`Authorization: Bearer <token>`). The
caller's identity is the `name` claim in that token.

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Plans in the configured Maxio product family, with price, currency, interval, and trial terms. |
| `POST` | `/api/subscriptions` | Body `{ "planHandle": "eshop-pro" }`. Creates the Maxio customer if needed and enrolls the caller. Returns `201` with the subscription, or `200` with `alreadySubscribed: true` for a repeat request. |
| `GET` | `/api/my-subscriptions` | All subscriptions for the caller, including state, period end, and next billing date. |

## Configuration

`PublicApi` binds the `Maxio` configuration section. No credential, site, or
catalog value is hard-coded.

| Key | Environment variable used to seed it | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | none (optional override) | no |

When `Maxio:BaseUrl` is set it is used as the API base address. Otherwise the
base address is `https://{subdomain}.chargify.com` for the US environment, or
`https://{subdomain}.ebilling.maxio.com` when `MAXIO_ENVIRONMENT=EU`.

Load the environment values into the PublicApi **user-secrets** store (outside
the repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
# optional:
# dotnet user-secrets set "Maxio:BaseUrl" "https://your-site.chargify.com" --project src/PublicApi
```

In production, provide the same keys through your normal configuration
provider (for example the `Maxio__ApiKey` environment variable). The original
`MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY`
environment variables are also honored as fallbacks when the corresponding
`Maxio:*` keys are empty.

## How the integration stays idempotent

- The eShop user name is mapped to a deterministic Maxio customer reference
  (`eshop-user-{username}`), so a user has at most one Maxio customer.
- Enrollment references are deterministic per user and plan
  (`eshop-user-{username}-sub-{plan}`). Maxio enforces unique references; a
  racing duplicate create is reconciled by looking the reference up.
- A per-user in-process lock avoids duplicate work from double-clicks. Maxio
  remains the source of truth, so the reference-based reconciliation also
  protects across processes.
- Subscribing twice to the same plan returns the existing current subscription
  (`alreadySubscribed: true`) rather than creating another one. Different plans
  are separate subscriptions.
- Because the seeded plans do not require a payment method, enrollment uses the
  documented `payment_collection_method: "remittance"`; no card data is
  collected or stored by eShopOnWeb.

## Implementation layout

- `src/ApplicationCore/Interfaces/ISubscriptionService.cs` — provider-neutral
  contract used by the API.
- `src/ApplicationCore/Entities/Subscriptions/` — plan/subscription models.
- `src/Infrastructure/Maxio/` — options, typed HTTP client, retry handler,
  subscription service, and Maxio DTOs.
- `src/PublicApi/SubscriptionEndpoints/` — the three minimal API endpoints.
- `src/PublicApi/MaxioServiceCollectionExtensions.cs` — options validation,
  HttpClient, Basic auth, and DI registration.

The Maxio client uses the documented Advanced Billing endpoints:
`GET /product_families.json`,
`GET /product_families/{id}/products.json`,
`GET /site.json`,
`GET /customers/lookup.json?reference=...`,
`POST /customers.json`,
`GET /customers/{id}/subscriptions.json`,
`POST /subscriptions.json`, and
`GET /subscriptions/lookup.json?reference=...`.

## Verify it locally

1. Start PublicApi (in-memory database, roll forward to the installed runtime):

   ```bash
   UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major \
     dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

   The launch profile listens on `https://localhost:55403` (and
   `http://localhost:55404`). Use ports inside your assigned
   `APP_PORT_BLOCK_BASE` block.

2. Get a bearer token:

   ```bash
   TOKEN=$(curl -sS -k -H "Content-Type: application/json" \
     -X POST https://localhost:55403/api/authenticate \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
     | python -c "import sys,json; print(json.load(sys.stdin)['token'])")
   ```

3. List plans (should include `eshop-pro` and `basic-plan`):

   ```bash
   curl -sS -k -H "Authorization: Bearer $TOKEN" \
     https://localhost:55403/api/subscription-plans
   ```

4. Subscribe to Pro, then repeat the exact request to prove idempotency:

   ```bash
   curl -sS -k -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
     -X POST https://localhost:55403/api/subscriptions \
     -d '{"planHandle":"eshop-pro"}'
   ```

   The first call returns `201` with `alreadySubscribed: false`; the second
   returns `200` with `alreadySubscribed: true` and the same subscription id.
   The response contains plan, price, state, `currentPeriodEndsAt`, and
   `nextBillingAt`.

5. Read the caller's subscriptions:

   ```bash
   curl -sS -k -H "Authorization: Bearer $TOKEN" \
     https://localhost:55403/api/my-subscriptions
   ```

6. Confirm isolation with a different seeded user (`admin@microsoft.com` uses
   the same password), and confirm that a request without a token returns
   `401`.

## Automated tests

```bash
DOTNET_ROLL_FORWARD=Major dotnet test tests/UnitTests/UnitTests.csproj
```

The Maxio tests use a mocked client and do not call the network.
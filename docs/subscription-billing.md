# Subscription billing (Maxio Advanced Billing)

An additive, parallel capability on `PublicApi`: a logged-in shopper browses plans,
subscribes, and sees the subscription in their account. The existing catalog/basket/order
flow is untouched. Maxio is the billing system of record — there is no local
`userId ↔ subscription` table to get out of sync.

## What was added

| Route | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured Maxio product family |
| `POST /api/subscriptions` | Body `{ "planHandle": "eshop-pro" }`; enrolls the JWT's user |
| `GET /api/my-subscriptions` | The JWT's user's subscriptions, read from Maxio |

All three require a bearer token from `POST /api/authenticate` (JWT identity; the body
cannot choose which user is billed).

Code lives in `src/PublicApi/Subscriptions/`:

- `MaxioSettings.cs` — binds `Maxio:ApiKey`, `Maxio:Subdomain`,
  `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`; maps `MAXIO_API_KEY`,
  `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`, `MAXIO_BASE_URL` onto them.
- `MaxioClient.cs` — typed `HttpClient`: basic auth (`API key : X`), JSON `.json`
  endpoints, `uniqueness_token` on writes, pagination for catalog reads.
- `SubscriptionService.cs` — plan selection, idempotent customer/subscription creation,
  and API-facing mapping. `SubscriptionGate` serializes concurrent requests per
  user+plan in-process.
- `Subscription*Endpoint.cs` — minimal endpoints following the existing
  `MinimalApi.Endpoint.IEndpoint` convention.

Design decisions worth knowing:

- The Maxio customer `reference` is `eshop:<userId>`; the subscription `reference` is
  `eshop:<userId>:<planHandle>`. Maxio lookups by reference make retrying safe across
  processes and restarts, without a local database.
- A customer is created only after a `404` lookup. A duplicate-reference `422` is
  treated as a race and resolved by reading the customer back.
- A subscription is never created if Maxio's subscription lookup already finds one for
  the user+plan. A deterministic, short-window `uniqueness_token` closes the
  double-click race; a `409/422` is resolved by reading back the winner.
- Subscriptions use `payment_collection_method: "remittance"` — no card capture or
  3-DS is involved. Plans that `require_credit_card` or are archived are not offered.
- Maxio numeric IDs are never stored; handles (`handle:<family>`) are used instead.
- `Maxio:BaseUrl`, when set, is used verbatim as the base address (a trailing `/` is
  added only if needed for relative-path resolution). Otherwise it is derived as
  `https://{Maxio:Subdomain}.chargify.com`.

## Configuration (no values in this repository)

Credentials are read from the environment and stored in .NET user-secrets, outside the
clone:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Setting the `MAXIO_*` environment variables (or `Maxio__*` config variables) is also
enough to run the same build against a different site/catalog; they are applied last
and override user-secrets.

## Run

```bash
DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true \
  ASPNETCORE_ENVIRONMENT=Development \
  ASPNETCORE_URLS=https://localhost:52463 \
  dotnet run --project src/PublicApi/PublicApi.csproj --no-build
```

`global.json` uses `rollForward: latestMajor` so the .NET 10 SDK can build the net8.0
projects. Keep this one process running for all verification steps: the in-memory
identity database is reseeded on restart and seeded user IDs change.

## Verify by hand

Use your assigned HTTPS port (the launch profile uses 52463). Everything below is a
`curl` invocation; `-k` is only needed if the dev certificate is not trusted.

1. **Get a token** (demo user is seeded at startup):

   ```bash
   curl -k -X POST https://localhost:52463/api/authenticate \
     -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   ```

   Copy `token` from the response into `TOKEN` for the remaining calls.

2. **Browse plans** — expect `basic-plan` (2900 cents) and `eshop-pro` (29900 cents):

   ```bash
   curl -k https://localhost:52463/api/subscription-plans \
     -H "Authorization: Bearer $TOKEN"
   ```

3. **Subscribe** — expect `201`, `created: true`, `state: "active"`, `priceInCents`,
   and a `nextBillingDate`:

   ```bash
   curl -k -X POST https://localhost:52463/api/subscriptions \
     -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"planHandle":"eshop-pro"}'
   ```

4. **Double-click** — repeat step 3. Expect `200`, `created: false`, and the *same*
   subscription id. No second customer or subscription is created in Maxio.

5. **See it in the account**:

   ```bash
   curl -k https://localhost:52463/api/my-subscriptions \
     -H "Authorization: Bearer $TOKEN"
   ```

   The id, plan, price, state, and next billing date match Maxio exactly.

6. **Negative checks** (optional): omitting the bearer token returns `401`; an unknown
   `planHandle` returns `404`; `basic-plan` creates a second, independent subscription.

7. **Cross-check against Maxio** (credentials stay in the shell):

   ```bash
   curl -sS -u "${MAXIO_API_KEY}:X" -H 'Accept: application/json' \
     "https://${MAXIO_SITE_SUBDOMAIN}.chargify.com/subscriptions/<id>.json"
   ```

   Confirm `state`, `product_price_in_cents`, `next_assessment_at`, and
   `customer.reference` match the API response.

8. **Clean up sandbox data** (test-mode sites only; replace ids and customer id from
   step 7):

   ```bash
   curl -sS -u "${MAXIO_API_KEY}:X" -X POST -G \
     "https://${MAXIO_SITE_SUBDOMAIN}.chargify.com/subscriptions/<id>/purge.json" \
     -d "ack=<customerId>" --data-urlencode 'cascade[]=customer'
   ```

## Automated checks

```bash
DOTNET_ROLL_FORWARD=Major dotnet build eShopOnWeb.sln
DOTNET_ROLL_FORWARD=Major dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj \
  --filter "FullyQualifiedName~SubscriptionServiceTests"
```

The five new unit tests cover idempotent replay, customer reuse, duplicate-submission
recovery, plan filtering, and the empty account case. The pre-existing integration
tests have four JWT `401` failures on the unmodified baseline under this .NET 10
runtime; they are unrelated to this feature.

## Maxio contract sources

- Authentication and site base URL: <https://developers.maxio.com/http/getting-started/authentication>
- Create/read/lookup customers: <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/overview>
- Product family → products (accepts `handle:`): <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family>
- Create/lookup/read subscriptions: <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/overview>
- Duplicate prevention (`uniqueness_token`): <https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention>

# Maxio Subscription Billing

eShopOnWeb is one-time commerce (Catalog → Basket → Order). This document covers the
**additive, parallel** recurring-subscription capability added to it, with
**Maxio Advanced Billing** as the billing system of record. It does not replace the
existing cart/checkout flow — a shopper can order items and hold subscriptions at the
same time.

The Maxio OpenAPI specification in [`/maxio-spec`](../maxio-spec/maxio/openapi.yaml) is the
authoritative contract for every Maxio interaction: endpoints, parameters, request/response
schemas, the auth scheme, server templating, and error models. The integration in this repo
is built strictly against that spec.

## Endpoints (src/PublicApi, JWT-authenticated)

| Method | Route | Purpose |
|--------|-------|---------|
| GET | `/api/subscription-plans` | Lists the subscribable plans (products of the configured product family, excluding archived ones). |
| POST | `/api/subscriptions` | Subscribes the authenticated user to a plan. Body: `{ "productHandle": "eshop-pro" }`. Idempotent. |
| GET | `/api/my-subscriptions` | Lists the authenticated user's subscriptions (any state, newest first). |

All three require a bearer token from `POST /api/authenticate` (the storefront cookie does
not work here). The caller's identity comes from the token's name claim (the account's email
address); there is no user id in the request or body.

Subscribe responses include the plan name/handle, price, state, and next billing date
(`nextBillingDate` = the subscription's `next_assessment_at`, falling back to
`current_period_ends_at`), plus `wasCreated` — `false` when an existing live subscription was
returned instead of creating a new one.

Status codes: `200` on success (subscribe returns `200` both when it creates and when it
replays an existing subscription, distinguished by `wasCreated`), `401` when unauthenticated,
`404` for an unknown plan handle, `422` when Maxio rejects the enrollment (its error messages
are passed through), `503` when the Maxio integration is not configured, `502` when Maxio
fails in a way the endpoints do not translate.

## Architecture

```
src/PublicApi/SubscriptionEndpoints/     HTTP endpoints + DTOs (thin)
        │  ISubscriptionBillingService
src/ApplicationCore/SubscriptionBilling/ domain contract + read models (no Maxio knowledge)
        │  implemented by
src/Infrastructure/Maxio/
        ├── MaxioBillingService.cs       orchestration: idempotent customer + subscribe logic
        ├── MaxioGateway.cs              HTTP client built against the OpenAPI spec
        ├── MaxioOptions.cs              "Maxio" configuration section binding
        └── Models/                      wire shapes (snake_case, per spec schemas)
```

- `ApplicationCore` defines `ISubscriptionBillingService` and the projection records
  (`SubscriptionPlanInfo`, `UserSubscriptionInfo`, `UserSubscriptionResult`) — the
  storefront-facing contract, free of Maxio specifics.
- Enrollments are created with `payment_collection_method: remittance`. The eShopOnWeb demo
  plans are seeded without a payment method (no card capture, no 3-DS), and a Maxio site
  configured for `automatic` collection rejects a cardless signup that carries an immediate
  balance (`422 "No payment method was on file for the $X balance"`). `remittance` — the
  spec's own cardless create-subscription example — accepts the enrollment: the subscription
  goes `active` immediately and the balance is collected outside the platform. A site with
  cards on file and automatic collection would use `automatic` instead (one constant in
  `MaxioBillingService.CollectionMethod`).
- `Infrastructure/Maxio` implements it. `MaxioGateway` owns all HTTP concerns: spec paths and
  query parameters, the wrapped JSON envelopes (`{"product": …}`, `{"customer": …}`,
  `{"subscription": …}`), pagination (`per_page` capped at the spec maximum of 200), retries
  (429 honoring `Retry-After`; 5xx on GETs only, since a POST may already have been applied
  server-side), and translation of the spec's error model (`{"errors": […]}` or
  `{"errors": {field: message}}`) into `MaxioApiException`.
- Auth per the spec's security scheme: HTTP Basic with the **API key as the username and `x`
  as the password**. Base address: `Maxio:BaseUrl` verbatim when set, otherwise the spec's
  default server template `https://{site}.chargify.com` with the site subdomain
  (`MAXIO_ENVIRONMENT=EU` selects the spec's EU template `https://{site}.ebilling.maxio.com`
  when no `BaseUrl` override is configured).

Spec operations used (all from `/maxio-spec`):

- `GET /products.json` — list products (filtered client-side to the configured product family).
- `GET /customers/lookup.json?reference=` — find a customer by unique reference (404 = none).
- `POST /customers.json` — create a customer (reference must be unique per site).
- `GET /subscriptions.json?customer_id=` — list a customer's subscriptions.
- `GET /subscriptions/lookup.json?reference=` — find a subscription by reference.
- `POST /subscriptions.json` — create a subscription (`product_handle` + `customer_id`).

## Identity and idempotency

Every eShopOnWeb user maps to exactly one Maxio customer through a deterministic, unique
**customer reference**: `eshop-<sanitized-username>` (e.g. `eshop-demouser-microsoft-com`).
Sanitization is deterministic (lower-case ASCII alphanumerics and dashes; long inputs are
truncated with a stable hash suffix), so the same account always resolves to the same
customer — even across app restarts with the in-memory identity database.

Subscribe is idempotent at three levels:

1. **Customer**: lookup-by-reference first; create only when missing. If create loses a
   uniqueness race (422 — a concurrent request created it), the customer is re-read instead
   of failing.
2. **Plan**: before creating, the user's existing subscriptions are listed; a live
   subscription (any state other than the spec's end-of-life `canceled`, `expired`,
   `failed_to_create`, `trial_ended`) to the requested plan is returned as-is
   (`wasCreated: false`).
3. **Concurrency**: a per-user `SemaphoreSlim` serializes subscribe calls for the same user
   within the process, so a double-click cannot slip a second check-then-create past the
   first. Subscriptions also carry a deterministic reference
   (`<customer-reference>-<plan-handle>`, with `-2`, `-3`, … suffixes when an earlier ended
   subscription occupies it) for traceability in Maxio.

> **Scaling note**: the per-user lock is process-local. Running multiple PublicApi instances
> behind a load balancer would need a distributed lock (or Maxio-side uniqueness enforcement)
> for the same guarantee across instances. The customer-reference uniqueness race is already
> handled via the 422 fallback.

## Configuration

Settings bind from the `Maxio:` configuration section — no values are hard-coded anywhere in
the repo:

| Key | Source env var | Purpose |
|-----|----------------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (Basic-auth username). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain for base-URL derivation. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family whose products are the plans. |
| `Maxio:BaseUrl` | — | Optional: used verbatim as the API base address instead of deriving from the subdomain. |

`Program.cs` (PublicApi) maps the `MAXIO_*` environment variables onto these keys at startup,
so the app runs with **either** user-secrets **or** environment variables alone; when both are
present, the environment variable wins. `src/PublicApi/appsettings.json` declares the section
with empty placeholders (no values).

To configure a development machine with user-secrets (stored outside the repository, under
`%APPDATA%\Microsoft\UserSecrets\<UserSecretsId>`):

```bash
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

User-secrets load when `ASPNETCORE_ENVIRONMENT=Development` (as the launch profiles set).

## Running and verifying locally

```bash
# This repo pins SDK 8.0.x in global.json but may only have a newer SDK installed:
# roll forward (global.json sets rollForward: latestMajor) and:
export DOTNET_ROLL_FORWARD=Major

# No SQL Server LocalDB here — use the in-memory database (data is lost on restart):
export UseOnlyInMemoryDatabase=true

dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
```

Then, with the dev cert trusted (`dotnet dev-certs https --check`):

```bash
# 1. Get a bearer token (seeded demo user):
TOKEN=$(curl -sk -X POST https://localhost:53163/api/authenticate \
  -H "Content-Type: application/json" \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' | jq -r .token)

# 2. Browse plans:
curl -sk https://localhost:53163/api/subscription-plans -H "Authorization: Bearer $TOKEN"

# 3. Subscribe (idempotent — run it twice):
curl -sk -X POST https://localhost:53163/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"productHandle":"eshop-pro"}'

# 4. See it reflected in the account:
curl -sk https://localhost:53163/api/my-subscriptions -H "Authorization: Bearer $TOKEN"
```

Ports come from the launch profile (`https://localhost:53163`); adjust to your assigned port
block if different.

> **Note**: the verification runs for this integration left `demouser@microsoft.com`
> subscribed to `eshop-pro` in the sandbox. If you run the flow above with that user, the
> first subscribe returns `wasCreated: false` with the existing subscription — that is the
> idempotency path working. To observe `wasCreated: true`, subscribe `demouser` to
> `basic-plan`, or authenticate as `admin@microsoft.com` and subscribe it to `eshop-pro`.

## Tests

- `tests/UnitTests/Infrastructure/Maxio/` — `MaxioBillingServiceTests` (idempotency, customer
  race recovery, plan filtering, reference sanitization), `MaxioGatewayTests` (request shapes,
  pagination, 404/422 handling against a fake handler), `MaxioOptionsTests` (base-URL rules).
- `tests/PublicApiIntegrationTests/SubscriptionEndpoints/` — endpoint tests over the real
  `Program` host with an in-memory fake billing service (auth requirements, DTO shapes,
  idempotent subscribe, unknown-plan 404).

> **Test-host note**: these tests (and the pre-existing token-based tests, via
> `ProgramTest.NewClient`) use an `https://localhost` client BaseAddress. The app calls
> `UseHttpsRedirection()` and TestServer has no https endpoint of its own, so plain-http test
> requests get 307-redirected — and `HttpClient` strips the `Authorization` header when a
> redirect changes the origin, which made every token-bearing request arrive unauthenticated
> (401). This is a pre-existing fixture issue in the repo snapshot, independent of the Maxio
> work; the one-line BaseAddress fix in `ProgramTest.NewClient` also un-breaks the four
> pre-existing admin-token tests.

```bash
dotnet test tests/UnitTests/UnitTests.csproj
dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj
```
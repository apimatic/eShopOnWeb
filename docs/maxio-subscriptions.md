# Maxio Subscription Billing

eShopOnWeb is one-time commerce today (Catalog → Basket → Order). This document describes an
**additive, parallel** recurring-subscription capability that uses **Maxio Advanced Billing** as
the billing system of record. It does **not** replace the existing cart/checkout flow — the two
coexist.

The hero flow is **Subscribe**: a logged-in shopper browses available plans, subscribes to one,
and sees it reflected in their account. A Maxio customer is ensured for the eShopOnWeb user
(idempotently), the shopper is enrolled in the plan, and the plan / price / state / next billing
date are confirmed back.

---

## Endpoints (on `src/PublicApi`, JWT-authenticated)

All three endpoints require a bearer token from `POST /api/authenticate`. The caller's identity
comes from the token (the `name` claim is resolved to an Identity user); there is no role
requirement — any logged-in shopper can subscribe.

| Method | Route                   | Purpose                                                        |
|--------|-------------------------|----------------------------------------------------------------|
| GET    | `/api/subscription-plans` | Lists the subscribable plans in the configured product family. |
| POST   | `/api/subscriptions`      | Subscribes the authenticated user to a plan (idempotent).       |
| GET    | `/api/my-subscriptions`   | Lists the authenticated user's subscriptions (any state).       |

### `GET /api/subscription-plans`

Returns the plans offered by the configured Maxio product family. In Maxio's catalog a *plan* is
a **product** belonging to a product family.

```jsonc
{
  "subscriptionPlans": [
    {
      "id": 7131000,            // Maxio product id (informational; re-seeded sites reassign ids)
      "handle": "basic-plan",   // STABLE identifier — use this to subscribe
      "name": "Basic Plan",
      "description": null,
      "priceInCents": 2900,     // $29.00
      "interval": 1,
      "intervalUnit": "month",
      "taxable": false
    }
  ]
}
```

> Plans are filtered to the family named by `Maxio:ProductFamilyHandle` and excludes archived
> products. The Maxio *List Products* endpoint has no family filter, so products are fetched
> (paged, `per_page=200`) and filtered client-side. **Use `handle`, never the numeric `id`,** to
> identify a plan — Maxio reassigns numeric ids when a site is re-seeded, but handles are stable.

### `POST /api/subscriptions`

Request body:

```jsonc
{
  "productHandle": "eshop-pro",  // required — the plan handle from the list above
  "firstName": null,             // optional override for the Maxio customer record
  "lastName": null               // optional override
}
```

Responses:

- **`201 Created`** — a new subscription was created.
- **`200 OK`** — the user already had a non-terminal subscription for this plan; the existing one
  is returned (this is the idempotent replay path — see below).
- **`404 Not Found`** — `productHandle` is not an offered plan in the configured family.
- **`401 Unauthorized`** — missing/invalid token.
- **`502 Bad Gateway`** — the Maxio API returned an error (the message includes Maxio's `errors`).

The response body confirms plan, price, state and next billing date:

```jsonc
{
  "subscription": {
    "id": 95847271,
    "reference": "eshop-sub-<userId>-eshop-pro",
    "state": "active",
    "planHandle": "eshop-pro",
    "planName": "Pro Plan",
    "priceInCents": 29900,       // $299.00
    "interval": 1,
    "intervalUnit": "month",
    "activatedAt": "2026-12-22T18:24:06Z",
    "currentPeriodStartedAt": "2026-12-22T18:24:04Z",
    "nextBillingAt": "2027-01-22T18:24:04Z",  // next billing date
    "createdAt": "2026-12-22T18:24:04Z",
    "expiresAt": null,
    "canceledAt": null
  }
}
```

`nextBillingAt` is mapped from Maxio's `current_period_ends_at`, which the Maxio API defines as
the end of the current recurring period — i.e. when the next regularly scheduled charge occurs.

### `GET /api/my-subscriptions`

Returns every subscription for the caller's Maxio customer, in any state (active, past_due,
canceled, …), newest first. Returns an empty list if no Maxio customer exists yet for the user.

---

## Configuration

Settings are bound from the **`Maxio:`** configuration section using exactly these keys. **No
secret values are stored in the repository** — supply them via .NET user secrets (local dev) or
environment variables / host configuration.

| Key                       | Env fallback                 | Meaning                                                                 |
|---------------------------|------------------------------|-------------------------------------------------------------------------|
| `Maxio:ApiKey`            | `MAXIO_API_KEY`              | Maxio API key (Basic-auth username; password is the literal `x`).        |
| `Maxio:Subdomain`         | `MAXIO_SITE_SUBDOMAIN`       | Maxio site subdomain; base URL is derived from it.                       |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family that contains the plans.                 |
| `Maxio:BaseUrl`           | —                            | Optional. When set, used **verbatim** as the API base address instead of deriving one from the subdomain. |

### Base URL resolution

Per the Maxio OpenAPI specification's server template (`https://{site}.chargify.com`):

1. If `Maxio:BaseUrl` is set → use it verbatim (a trailing `/` is added if missing).
2. Otherwise → `https://{Maxio:Subdomain}.chargify.com/`.

### Loading secrets into .NET user secrets (local development)

The PublicApi project has a `UserSecretsId`. Load the credentials from the environment into user
secrets (stored **outside** the repo, under `%APPDATA%\Microsoft\UserSecrets\...`):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey"            "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain"         "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
# optional, only to override the derived base URL:
# dotnet user-secrets set --project src/PublicApi "Maxio:BaseUrl" "https://your-host/"
```

User secrets are read automatically when `ASPNETCORE_ENVIRONMENT=Development`. The environment
variable fallbacks (`MAXIO_API_KEY`, etc.) are applied automatically at startup, so the same build
also runs when secrets are supplied via the environment instead.

> `src/PublicApi/appsettings.json` contains an **empty** `Maxio` section that documents the key
> names. It holds no values; real values come from user secrets / environment / host config.

---

## Architecture

The feature is layered to match the existing solution structure. Maxio is the **system of record**;
no local database table maps users to subscriptions.

```
src/ApplicationCore/
  Subscriptions/
    SubscriptionPlan.cs          # plan model (a Maxio product)
    Subscription.cs              # subscription model
    SubscriptionSignup.cs        # subscribe input
    SubscriptionResult.cs        # subscribe outcome (+ whether it was newly created)
  Interfaces/
    ISubscriptionBillingService.cs   # the billing contract
  Exceptions/
    UnknownSubscriptionPlanException.cs

src/Infrastructure/Maxio/
  MaxioOptions.cs               # Maxio: config binding + env fallbacks + base-URL resolution
  IMaxioClient.cs               # low-level Maxio API client contract
  MaxioClient.cs                # HttpClient client built against maxio-spec/openapi.yaml
  MaxioDtos.cs                  # request/response DTOs mirroring the spec schemas
  MaxioNullableDateTimeConverter.cs  # tolerant timestamp parsing
  MaxioApiException.cs          # status code + Maxio error model
  MaxioSubscriptionService.cs   # orchestrates the flow (idempotency, plan lookup, mapping)

src/PublicApi/SubscriptionEndpoints/
  GetSubscriptionPlansEndpoint.cs   (+ response DTO)
  SubscribeEndpoint.cs              (+ request/response DTOs)
  GetMySubscriptionsEndpoint.cs     (+ response DTO)
  SubscriptionPlanDto.cs
  SubscriptionDto.cs
```

`Infrastructure/Dependencies.cs` registers the integration (`MaxioOptions`, the typed
`IMaxioClient` HTTP client, and `ISubscriptionBillingService`). The clients are constructed
lazily, so hosts that don't use the feature are unaffected when Maxio isn't configured.

### Maxio API contract

Every Maxio interaction is built against the OpenAPI specification in **`maxio-spec/maxio/openapi.yaml`**
(the authoritative contract):

- **Auth** — the spec's `BasicAuth` scheme: HTTP Basic with the API key as username and `x` as
  password.
- **Endpoints used** — `GET /customers/lookup.json`, `POST /customers.json`,
  `GET /products.json`, `GET /subscriptions/lookup.json`,
  `GET /customers/{id}/subscriptions.json`, `POST /subscriptions.json`.
- **Error model** — `{ "errors": … }` is surfaced through `MaxioApiException`.
- **Timestamps** — parsed tolerantly (offsets normalized to UTC; empty strings treated as null).

### Idempotency (the double-click guarantee)

Maxio is the source of record and the eShopOnWeb user id is encoded into deterministic Maxio
`reference` values:

- Customer: `eshop-cust-{userId}`
- Subscription: `eshop-sub-{userId}-{productHandle}`

Maxio enforces uniqueness of customer references, and every write path first checks for an existing
non-terminal subscription. On top of that, the whole subscribe flow is **serialized per user** with
an in-process gate (`SemaphoreSlim` keyed by user id), so repeated or overlapping calls — a
double-clicked Subscribe button firing two concurrent requests — can never create duplicate
customers or subscriptions:

1. The per-user gate ensures only one subscribe runs for a given user at a time within the process.
2. Look up the customer by reference; create only if absent (a concurrent-create `422` is recovered
   by re-looking-up).
3. List the customer's subscriptions; if a non-terminal one for the same plan exists, return it
   (`200`, `Created=false`) — nothing is created.
4. Otherwise look the subscription up by its reference (race guard), then create it. A concurrent
   `422` on create is recovered by re-looking-up.

A subscription in a terminal state (`canceled`, `expired`, `failed_to_create`) is treated as
replaceable: a new subscribe attempt creates a fresh subscription.

> The gate is **per-process**. A multi-instance deployment would additionally need a distributed
> lock (e.g. Redis) — or a Maxio-side uniqueness constraint — to serialize subscribe calls across
> instances. Customer creation is already safe across instances (Maxio enforces customer-reference
> uniqueness); only subscription creation relies on the gate.

### Payment collection: `remittance`

The eShopOnWeb subscribe flow never collects a card or bank account (no card-capture / 3-DS UI).
Subscriptions are therefore created with **`payment_collection_method: remittance`** — the
spec-sanctioned no-card collection method (it appears in the spec's `Collection-Method` enum and in
its own "Basic" create-subscription example). With `automatic` collection the site rejects the
signup with `422 "No payment method was on file"` because there is no payment profile to charge;
`remittance` issues an invoice instead and still yields an `active` subscription with a real next
billing date. This choice is robust across sites: remittance never requires a payment method.

---

## Running and verifying

### Prerequisites

- .NET SDK (the repo's `global.json` is set to `rollForward: latestMajor` so the .NET 10 SDK can
  build the net8.0 projects).
- Maxio sandbox credentials in the environment (`MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`,
  `MAXIO_DEFAULT_PRODUCT_FAMILY`) or in PublicApi user secrets.
- A trusted HTTPS dev certificate: `dotnet dev-certs https --trust`.
- No SQL Server LocalDB needed — run with `UseOnlyInMemoryDatabase=true`.

### Run the API

```bash
# from the repo root
UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development \
  dotnet run --project src/PublicApi --launch-profile PublicApi
```

PublicApi listens on `https://localhost:53543` (and `http://localhost:53544`).

### Verify the hero flow

```bash
API="https://localhost:53543"

# 1) Authenticate (demo user) and capture the bearer token
TOKEN=$(curl -sk -X POST "$API/api/authenticate" \
  -H "Content-Type: application/json" \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c "import json,sys; print(json.load(sys.stdin)['token'])")

# 2) List plans
curl -sk -H "Authorization: Bearer $TOKEN" "$API/api/subscription-plans"

# 3) Subscribe (first call → 201 Created)
curl -sk -w "\nHTTP %{http_code}\n" -X POST "$API/api/subscriptions" \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"productHandle":"eshop-pro"}'

# 4) Subscribe again (idempotent → 200 OK, same subscription id, nothing duplicated)
curl -sk -w "\nHTTP %{http_code}\n" -X POST "$API/api/subscriptions" \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"productHandle":"eshop-pro"}'

# 5) See it reflected in the account
curl -sk -H "Authorization: Bearer $TOKEN" "$API/api/my-subscriptions"

# 6) Unauthenticated → 401
curl -sk -o /dev/null -w "HTTP %{http_code}\n" "$API/api/subscription-plans"
```

---

## Tests

- **Unit tests** (`tests/UnitTests/Infrastructure/Maxio/`) — `MaxioSubscriptionService` logic is
  covered with an in-memory `IMaxioClient` fake (no network): plan filtering, idempotency,
  terminal-state replacement, name derivation, race recovery, base-URL resolution, and timestamp
  parsing. Run: `dotnet test tests/UnitTests`.
- **Integration tests** (`tests/PublicApiIntegrationTests/SubscriptionEndpoints/`) — exercise the
  real endpoints through `WebApplicationFactory`. The authenticated happy-path tests call the live
  Maxio sandbox and **run only when `MAXIO_API_KEY` and `MAXIO_SITE_SUBDOMAIN` are set**; otherwise
  they are reported inconclusive. The subscribe-flow test cleans up the customer/subscription it
  creates (via the spec's purge endpoint). Run: `dotnet test tests/PublicApiIntegrationTests`.

> Note: the integration test host forces an HTTP-only endpoint (`ProgramTest`) so that
> `UseHttpsRedirection` cannot issue a cross-origin 307 redirect — .NET's `HttpClient` strips the
> `Authorization` header on cross-origin redirects, which would otherwise make every authenticated
> test fail with 401 regardless of the ambient `ASPNETCORE_URLS`.
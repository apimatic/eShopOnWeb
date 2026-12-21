# Maxio subscription billing (PublicApi)

This is an additive capability alongside the existing one-time Catalog → Basket → Order
flow. Maxio Advanced Billing is the system of record; eShopOnWeb stores no subscription
state of its own. The HTTP endpoints live in `src/PublicApi` and are JWT-authenticated.

## Configuration

Settings are bound from the `Maxio` configuration section (see `MaxioSettings`). No values
are stored in source control.

| Configuration key | Environment variable | Required | Purpose |
|---|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes | Maxio API key (HTTP Basic user name, password `X`) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes unless `Maxio:BaseUrl` is set | Selects `https://<subdomain>.chargify.com` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes | Handle of the family that contains the subscribe plans |
| `Maxio:BaseUrl` | `MAXIO_BASE_URL` (optional) | no | Used verbatim as the API base address when present |

`MAXIO_ENVIRONMENT` is not read by the app: sandbox vs production is a property of the
Maxio *site* (its subdomain), not a separate API host.

Load the sandbox values into this project's .NET user-secrets store once per machine
(values are never written into the repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
# Optional proxy/regional override; omit to derive from the subdomain:
dotnet user-secrets set "Maxio:BaseUrl" "https://<your-subdomain>.chargify.com" --project src/PublicApi/PublicApi.csproj
```

Environment variables take precedence over user-secrets when set; empty variables are
ignored so they cannot mask a configured value. Startup validation fails fast if the
required values are missing.

## Endpoints

| Method | Route | Result |
|---|---|---|
| `GET` | `/api/subscription-plans` | Plans in the configured family (handle, name, price, billing period) |
| `POST` | `/api/subscriptions` | Body `{"planHandle":"eshop-pro"}`. `201 Created` for a new subscription, `200 OK` with `alreadyExisting: true` for a retry |
| `GET` | `/api/my-subscriptions` | All Maxio subscriptions for the authenticated user's Maxio customer |

The identity (`unique_name`/`name` claim) comes from the validated JWT. To obtain a token
call `POST /api/authenticate` with the seeded PublicApi user; the Web host's cookie does
not work here.

## Idempotency and billing model

* Customer reference: `eshoponweb:user:<uppercased user email>`. Read via
  `GET /customers/lookup.json?reference=...`; create via `POST /customers.json` only on 404.
  Maxio documents customer references as unique, so this is the durable user ↔ Maxio
  mapping and survives app restarts (unlike the in-memory EF database).
* Subscription reference: `eshoponweb:subscription:<uppercased email>:<plan handle>`.
  `GET /subscriptions/lookup.json?reference=...` is checked before creation; the value is
  also sent when creating the subscription.
* Creation uses `product_handle` (stable) rather than numeric product IDs, and
  `payment_collection_method: "remittance"` with no payment profile, which is supported
  for plans configured without "Require payment method".
* A per-reference in-process semaphore prevents concurrent double clicks; Maxio's
  top-level `uniqueness_token` (UUID derived from the subscription reference) protects
  across instances. A `409` is reconciled by reading the subscription back before
  deciding whether to retry — Maxio explicitly notes duplicate prevention is not
  idempotent replay.
* Price/state/next billing date are projected from `product_price_in_cents`, `state` and
  `next_assessment_at` (falling back to `current_period_ends_at`).

## Verified Maxio contract

The implementation was checked against the official Advanced Billing reference
(<https://developers.maxio.com/llms-full.txt>) and live sandbox calls:

* <https://developers.maxio.com/http/getting-started/authentication>
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family> (`handle:` prefix accepted in the path)
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/products/read-product-by-handle>
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference>
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer>
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription>
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription>
* <https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/list-customer-subscriptions>
* <https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention>

## Manual verification (from the repository root)

Requires: .NET SDK (the repo pins 8.0.x with `rollForward: latestMajor`), a trusted HTTPS
dev cert (`dotnet dev-certs https --check --trust`), and the Maxio environment variables.

1. `dotnet test tests/UnitTests/UnitTests.csproj` — all tests pass.
2. Start only one PublicApi instance on the assigned port block:
   `UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=https://localhost:52583 dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile`
   (add `DOTNET_ROLL_FORWARD=Major` if the SDK pin is not changed).
3. Get a token:
   `curl -k -X POST https://localhost:52583/api/authenticate -H "Content-Type: application/json" -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'`
4. With `TOKEN=<token from step 3>`, check plans:
   `curl -k -H "Authorization: Bearer $TOKEN" https://localhost:52583/api/subscription-plans`
5. Subscribe (a plan handle from step 4):
   `curl -k -X POST https://localhost:52583/api/subscriptions -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -d '{"planHandle":"eshop-pro"}'`
6. Repeat step 5: the same subscription ID is returned with `alreadyExisting: true` and
   status `200`; no second customer or subscription is created.
7. Check the account:
   `curl -k -H "Authorization: Bearer $TOKEN" https://localhost:52583/api/my-subscriptions`
8. Confirm in Maxio (read-only, using the sandbox API key from the environment):
   `curl -u "$MAXIO_API_KEY:X" --get --data-urlencode "reference=eshoponweb:user:DEMOUSER@MICROSOFT.COM" "https://${MAXIO_SITE_SUBDOMAIN}.chargify.com/customers/lookup.json"`
   and the equivalent `subscriptions/lookup.json` call with
   `eshoponweb:subscription:DEMOUSER@MICROSOFT.COM:eshop-pro`.
9. Stop the app by the PID listening on your assigned port, never by process name.

Because `UseOnlyInMemoryDatabase=true` loses data on restart, use a fresh user identity
per run if you want to observe a brand-new customer creation; the Maxio reference scheme
itself is durable.

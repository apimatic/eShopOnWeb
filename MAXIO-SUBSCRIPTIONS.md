# Maxio subscription billing in eShopOnWeb

This adds an additive, parallel subscription capability to the existing one-time
catalog/basket/order flow. Maxio Advanced Billing is the system of record for
plans, customers, subscriptions, prices and billing dates.

## Endpoints (PublicApi)

All endpoints require a JWT bearer token issued by `POST /api/authenticate`.
The caller's identity is the token's name claim, resolved to the eShopOnWeb
`ApplicationUser`; clients never pass a user id.

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Lists non-archived plans from the configured Maxio product family. |
| `POST` | `/api/subscriptions` | Subscribes the caller to a plan. Body: `{ "planHandle": "..." }`. `planHandle` is optional (see default below) and may also be supplied as `?planHandle=...`. |
| `GET` | `/api/my-subscriptions` | Lists the caller's Maxio subscriptions. |

A successful first subscribe returns `201 Created`; a repeated subscribe for the
same live plan returns `200 OK` with `alreadySubscribed: true`. Subscription
payloads include `planHandle`, `planName`, `priceInCents`, `price`, `currency`,
`state`, and `nextBillingAt` (the end of the current billing period).

## Configuration

Bind the `Maxio` section with these exact keys:

| Key | Source | Required | Notes |
| --- | --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes | HTTP Basic user name; the API password is the literal `x`. |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes unless `BaseUrl` is set | Derives `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes | Plans and subscribe targets come only from this family. |
| `Maxio:BaseUrl` | (optional) | no | When set, used as the API base address instead of deriving one from the subdomain. |

Load the environment credentials into **PublicApi user-secrets** (never into
`appsettings*.json` or any other file in this repository):

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
# Optional override, if needed:
# dotnet user-secrets set "Maxio:BaseUrl" "https://your-maxio-host"
```

No plan handles, product ids, prices, subdomains, or API keys are hard-coded.
The same build works against a different Maxio site/catalog by changing only
configuration.

### Default plan

If a subscribe request omits a plan handle, the service picks the default plan
reported by `GET /api/subscription-plans` (`isDefault: true`). The rule is
catalog-driven: the highest-priced plan in the configured family that does not
require a payment method (ties broken by handle). On the seeded `cp-exp-4`
catalog this resolves to the Pro plan.

## Idempotency

Maxio is the system of record; no local subscription table is required.

- Each eShopOnWeb user maps to a Maxio customer with the deterministic
  reference `eshop-user-{userId}`. Customer creation is lookup-first and treats
  a duplicate-reference 422 as a successful lookup.
- Each user/plan pair uses the deterministic subscription reference
  `eshop-sub-{userId}-{planHandle}`. Before creating, the service lists the
  customer's subscriptions and returns any live/pending subscription for the
  same plan.
- A per-user striped async lock serializes concurrent requests in-process.
- Subscription creation also sends a Maxio `uniqueness_token`, derived from
  `(userId, planHandle, existing subscription count)`. A cross-process race
  therefore returns `409 Conflict`, after which the service re-reads the
  subscription instead of creating a duplicate. A deliberate later
  re-subscription gets a fresh token.
- The payment collection method is chosen from `site.json`:
  `remittance` for Relationship Invoicing sites, otherwise `invoice`. This lets
  plans configured without a required payment method subscribe without card
  capture / 3-DS.

> Multi-instance deployments should replace the in-process lock with a
> distributed lock. Maxio's uniqueness token and the live-subscription check
> already protect against duplicate subscriptions across instances.

## Running locally

```bash
# .NET 8 runtime/SDK mismatch on this machine:
export DOTNET_ROLL_FORWARD=Major

# No LocalDB; use the in-memory providers (data resets on restart):
export UseOnlyInMemoryDatabase=true
export ASPNETCORE_ENVIRONMENT=Development

dotnet run --project src/PublicApi --launch-profile PublicApi
```

PublicApi listens on `https://localhost:55423` (and redirects
`http://localhost:55424`).

## Verification guide

1. Start PublicApi as above.
2. Obtain a bearer token:

   ```bash
   curl -sk -X POST https://localhost:55423/api/authenticate \
     -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   ```

   Copy the `token` value into `TOKEN`.
3. Browse plans:

   ```bash
   curl -sk https://localhost:55423/api/subscription-plans \
     -H "Authorization: Bearer $TOKEN"
   ```

   Expect plans from the configured family; exactly one plan has
   `isDefault: true`.
4. Subscribe with an explicit plan (or send `{}` to use the default):

   ```bash
   curl -sk -X POST https://localhost:55423/api/subscriptions \
     -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"planHandle":"eshop-pro"}'
   ```

   Expect `201` and an `active` subscription with `priceInCents: 29900`,
   `currency: "USD"` and a `nextBillingAt` about one month out.
5. Repeat the same request. Expect `200` and `alreadySubscribed: true` with the
   same subscription id. This is the double-click guarantee.
6. Read the account view:

   ```bash
   curl -sk https://localhost:55423/api/my-subscriptions \
     -H "Authorization: Bearer $TOKEN"
   ```

   Expect the subscription(s) created above.
7. Without a token, all three endpoints return `401`.

## Tests

- `tests/UnitTests/Infrastructure/MaxioBillingServiceTests.cs` covers default
  plan selection, customer/subscription creation, idempotent re-subscribe, and
  concurrent subscribe calls (exactly one subscription created).
- Run them with:

  ```bash
  DOTNET_ROLL_FORWARD=Major dotnet test tests/UnitTests/UnitTests.csproj \
    --filter "FullyQualifiedName~MaxioBillingServiceTests"
  ```

# Maxio subscriptions

Subscriptions are separate from the basket and order checkout. PublicApi uses the
Maxio Advanced Billing API as the source of truth; it does not store catalog
prices or subscription state locally. All three endpoints require a PublicApi JWT:

- `GET /api/subscription-plans` lists unarchived products in the configured family.
  `priceInCents` is the current default recurring price; the response also includes
  the site's default currency and available setup, trial and tax terms. Prices
  can change between browsing and enrollment; this endpoint is not a price lock.
- `POST /api/subscriptions` takes `{"productHandle":"..."}`. A 200 response is
  the actual subscription, including its own recurring `productPriceInCents`,
  currency, state, and `nextBillingDate` (the current period end). A 202 means an
  enrollment is in progress or needs reconciliation; it is **not** confirmation.
  A 409 indicates a product ID/handle mismatch that requires reconciliation.
- `GET /api/my-subscriptions` reads the authenticated user's subscriptions from Maxio.

The integration does not capture payment details. It selects Maxio's documented
`remittance` collection method for Relationship Invoicing sites and `invoice`
for legacy sites. These create invoices rather than charging a card. **An active
subscription does not mean an invoice has been paid.** Do not grant paid
entitlements based on the subscription state alone. Products/sites that require a
payment profile or do not permit invoicing cannot be enrolled through this flow.
The reference app does not verify ownership of account email addresses, so the
integration disables Maxio invoice emails. Configure and require verified email
ownership before enabling billing communications. The integration does not lock
a quoted price during enrollment.

## Configuration

The PublicApi binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`,
and optional `Maxio:BaseUrl`. Without the override it uses
`https://{Subdomain}.chargify.com/`. An override may include a path; HTTPS is
required except for HTTP loopback used by tests. Set the following environment
variables or store their mapped settings in the PublicApi user-secrets store:

```bash
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj > /dev/null
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj > /dev/null
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj > /dev/null
```

The three named `MAXIO_*` variables override their corresponding section values
when present; `Maxio__BaseUrl` is the standard environment-variable form for the
optional override. Never put credentials in repository files. `MAXIO_ENVIRONMENT`
is not a Maxio API URL or a configuration key. Confirm the selected site is a
test site before testing: Maxio's `GET /site.json` exposes its `test` flag.

PublicApi requires a high-entropy `Authentication:JwtSigningKey` of at least 32
UTF-8 bytes outside Development. Configure the same secret for Web if Web issues
PublicApi tokens. The existing Compose configuration passes `Authentication__JwtSigningKey`
from the host to both services; set it securely before starting Compose. Outside
Development, neither host seeds the public demo
accounts, and startup fails if a previously seeded demo account still uses the
public default password. Change or remove such accounts before deployment. The
sample JWT key and sample user passwords are for Development only.

## Run and verify locally

In Git Bash from the repository root, with sandbox environment variables already
set and secrets loaded as above:

```bash
export ASPNETCORE_ENVIRONMENT=Development
export UseOnlyInMemoryDatabase=true
export DOTNET_ROLL_FORWARD=Major
PORT=$((APP_PORT_BLOCK_BASE + 3))
dotnet run --no-launch-profile --project src/PublicApi/PublicApi.csproj --urls "https://localhost:$PORT"
```

In a second shell, use the same `PORT` (or recompute it), then:

```bash
PORT=$((APP_PORT_BLOCK_BASE + 3))
BASE="https://localhost:$PORT"
TOKEN=$(curl -fsS "$BASE/api/authenticate" -H 'Content-Type: application/json' \
  -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
  | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')
curl -fsS "$BASE/api/subscription-plans" -H "Authorization: Bearer $TOKEN"
curl -fsS "$BASE/api/subscriptions" -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' -d '{"productHandle":"eshop-pro"}'
curl -fsS "$BASE/api/my-subscriptions" -H "Authorization: Bearer $TOKEN"
```

Use a handle returned by the first request for a different catalog. Repeat the
POST to verify it returns the same subscription. Two simultaneous POSTs may
produce 200 and 202; the 202 request can be checked again after the first
completes. These sandbox calls create a customer, subscription and invoice.
Stop the server when finished. The in-memory provider loses Identity IDs and
idempotency claims at restart, so do **not** rely on it to prevent duplicates
across restarts or across processes.

## Durable operation and uncertain outcomes

For production use the existing SQL Server-backed catalog and identity databases,
apply the catalog migrations (including `AddSubscriptionIntents`), and run every
API instance against the same catalog database. The primary key of the persisted
intent atomically claims a user, Maxio site ID and current product ID; a unique
handle key also protects against catalog re-seeding. This is committed before a
Maxio subscription-create request. The unique Maxio customer reference is derived
from the stable Identity user ID. Back up both databases together and do not
restore an old intent database against newer Maxio data without reconciliation.

Maxio's contract does not guarantee subscription-create idempotency or unique
subscription references. If a create's outcome is uncertain, the claim stays
pending and the application does not retry that create. A pending claim can also
remain after a crash before the remote call or after a definitive upstream
rejection. An operator should inspect the `SubscriptionIntents` row and Maxio:
its correlation reference is `eshop-` followed by the row's `Id`. If exactly one
matching subscription and its customer have been verified, an authorized
operator can reconcile its ID to the row. Do not blindly delete a pending claim
or repeat a create: a negative lookup alone does not establish that an earlier
request cannot still succeed. Investigate unresolved cases with Maxio.

The app is a reference sample, not a complete production commerce system. Review
its existing dependency-vulnerability warnings, identity provisioning, access
policies, billing operations, deployment, monitoring and backups before use.

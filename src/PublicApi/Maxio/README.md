# Maxio Advanced Billing integration

Additive subscription-billing capability for eShopOnWeb. Maxio (Advanced Billing, formerly
Chargify) is the billing system of record for recurring subscriptions; the existing
one-time commerce flow (Catalog → Basket → Order) is untouched.

## Endpoints

All endpoints are JWT-authenticated and exposed by the PublicApi project:

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Lists the subscription plans (Maxio products) in the configured product family. |
| `POST /api/subscriptions` | Subscribes the authenticated user to a plan (`{"productHandle": "..."}`). Idempotent. |
| `GET /api/my-subscriptions` | Lists the authenticated user's subscriptions. |

## Configuration

Bound from the `Maxio:` configuration section (values are supplied via .NET user-secrets;
no credential values are stored in this repository):

| Key | Environment variable | Purpose |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Site API key (Basic Auth username; password is the literal `x`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; the API base URL is derived as `https://{Subdomain}.chargify.com/`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family that contains the subscription plans. |
| `Maxio:BaseUrl` | — | Optional override; when set, used verbatim instead of deriving from the subdomain. |

Populate user-secrets (outside the repo) with:

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

## API contract (verified against the live sandbox)

The Maxio Advanced Billing REST API is consumed with plain HTTP (typed `HttpClient`, no SDK
dependency). Authentication is HTTP Basic with the API key as the username and `x` as the
password. Every operation below was verified live against the Maxio sandbox before use:

- `GET /product_families.json` → `[{"product_family": {id, name, handle, description, archived_at}}]`
  (no server-side handle filter; the client filters by handle).
- `GET /products.json?product_family_id={id}` → `[{"product": {id, name, handle, price_in_cents,
  interval, interval_unit, trial_type, taxable, request_credit_card, require_credit_card, archived_at}}]`.
  Products inside the configured family are the subscription plans.
- `GET /customers/lookup.json?reference={reference}` → `200 {"customer": {...}}` or `404` with an
  empty body when no customer exists.
- `POST /customers.json` with `{"customer": {reference, first_name, last_name, email, organization}}`
  → `201`. The `reference` must be unique per site; a duplicate returns `422`.
- `GET /customers/{customerId}/subscriptions.json` → `[{"subscription": {...}}]`.
- `POST /subscriptions.json` with `{"subscription": {customer_reference, product_handle,
  payment_collection_method}}` → `201 {"subscription": {...}}`.

Error bodies use `{"errors": ["..."]}` (occasionally a bare string); both shapes are parsed.

## Design notes

- **Customer idempotency.** The Maxio customer reference is `eshop-user-{identityUserId}` —
  deterministic, so a double-click (or a restart of the app against a stable identity store)
  resolves the same customer. A `422` from a concurrent create is caught and the existing
  customer is fetched.
- **Subscription idempotency.** Before creating, the customer's subscriptions are listed and
  any live (not canceled/expired) subscription to the same product handle is returned instead
  of creating a second one. A per-user `SemaphoreSlim` serializes concurrent subscribe calls
  within the process.
- **Payment collection.** Subscriptions are created with `payment_collection_method=remittance`
  (invoice billing). The sandbox plans do not require a credit card, and Maxio rejects cardless
  signups that would charge an immediate balance under automatic collection — invoice
  collection is what makes subscribe work without card capture.
- **Identity.** The JWT carries the user name; the endpoint resolves the Identity user to get
  the stable user id (customer reference) and email (Maxio customer record).
# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Subscription billing is **additive**: the existing Catalog → Basket → Order flow is unchanged.
Maxio is the billing system of record; the API carries no local subscription state.

| Method | Route | Description |
|---|---|---|
| `GET` | `/api/subscription-plans` | Plans in the configured Maxio product family (handle, name, price, interval). |
| `POST` | `/api/subscriptions` | Body: `{ "planHandle": "<handle from the plans endpoint>" }`. Creates or returns the user's existing Maxio subscription. |
| `GET` | `/api/my-subscriptions` | The authenticated user's subscriptions, with state and next billing date. |

All three require a JWT bearer token from `POST /api/authenticate`. The username claim in
that token identifies the shopper; no user id is sent by the caller.

### Configuration

Settings are bound from the `Maxio` configuration section:

- `Maxio:ApiKey` — from `MAXIO_API_KEY`
- `Maxio:Subdomain` — from `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` — from `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` — optional; when set, used verbatim as the API base address instead of
  deriving `https://{subdomain}.chargify.com`

The three credential values above are read from the environment and stored in .NET
user-secrets for local development; they are never checked into this repository. Startup
fails fast when required values are missing.

### Idempotency and billing behaviour

- Maxio customers are keyed by an app-owned `reference` derived from the authenticated
  username (`customers/lookup.json` before `POST /customers.json`).
- Maxio subscriptions are keyed by a deterministic `reference` per user + plan. Repeated
  or concurrent POSTs return the already-created subscription.
- Every money-moving POST carries a `uniqueness_token`; ambiguous 409/timeout responses are
  reconciled by reading subscriptions back from Maxio, never by blind retry.
- Requests are capped at four concurrent Maxio calls per subdomain and back off on 429.
- Plans without a required payment method are subscribed using `remittance` (Relationship
  Invoicing) or `invoice` (legacy Statements): no card capture or 3-DS is attempted, and
  Maxio invoices at renewal.
- The returned `nextBillingDate` is Maxio's `next_assessment_at` (falling back to
  `current_period_ends_at`).

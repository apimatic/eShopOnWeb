# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription Billing (Maxio Advanced Billing)

Recurring-subscription billing is handled by Maxio (the Chargify-successor platform) as the
system of record. This is an additive capability alongside the existing one-time cart/checkout
flow — it does not replace it. Endpoints live in `SubscriptionEndpoints/` and are JWT-authenticated;
the caller's identity comes from the token issued by `POST /api/authenticate`.

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/subscription-plans` | Lists the subscribable plans of the configured Maxio product family |
| POST | `/api/subscriptions` | Subscribes the caller to a plan (`{ "planHandle": "..." }`); idempotent |
| GET | `/api/my-subscriptions` | Lists the caller's subscriptions (plan, price, state, next billing date) |

### How idempotency works

Maxio is the only store of enrollment state (no local mapping table), so repeated subscribes are
made safe with deterministic reference values:

- The Maxio **customer** for an eShopOnWeb user is keyed by reference `eshop-cus:{username}`.
  Customer creation is a lookup-or-create, and a duplicate-reference conflict is resolved by
  reading the existing customer back.
- Each **subscription** carries reference `eshop-sub:{username}:{planHandle}` plus a
  `uniqueness_token` (Maxio's duplicate-prevention mechanism for mutating requests). Before
  creating, the user's existing subscriptions are checked for a live enrollment on the plan;
  a lost race (409/422 duplicate) is recovered by looking the subscription up by reference.
  Double-clicking (even concurrently) therefore never creates two customers or subscriptions.

Subscriptions are created with `payment_collection_method: "remittance"` (invoice billing), which
is what allows enrollment without card capture on plans configured with "payment method not
required".

### Configuration

Settings are bound from the `Maxio` configuration section (keys only — values are never stored in
the repository):

| Key | Source | Meaning |
|-----|--------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` env var or user-secrets | Maxio site API key (Basic Auth username; password is `x`) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` env var or user-secrets | Site subdomain; base URL derives to `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` env var or user-secrets | Product family containing the plans |
| `Maxio:BaseUrl` | user-secrets/config | Optional override; when set, used verbatim as the API base address (e.g. EU-hosted sites) |

In development, set the values via .NET user-secrets (never commit them):

```bash
dotnet user-secrets set --project src/PublicApi Maxio:ApiKey "<from MAXIO_API_KEY>"
dotnet user-secrets set --project src/PublicApi Maxio:Subdomain "<from MAXIO_SITE_SUBDOMAIN>"
dotnet user-secrets set --project src/PublicApi Maxio:ProductFamilyHandle "<from MAXIO_DEFAULT_PRODUCT_FAMILY>"
```

`Program.cs` also maps the `MAXIO_*` environment variables into the `Maxio` section when the
section does not already provide a value, so the app runs without user-secrets as long as the
environment variables are present.


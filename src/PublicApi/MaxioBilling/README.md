# Maxio Advanced Billing — Subscription Billing

Recurring-subscription billing for eShopOnWeb, with **Maxio Advanced Billing** as the
billing system of record. This is an additive, parallel capability: it does not touch or
replace the existing one-time commerce flow (Catalog → Basket → Order).

The capability is exposed as JWT-authenticated endpoints on the PublicApi host:

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Lists the subscribable plans of the configured Maxio product family |
| `POST /api/subscriptions` | Subscribes the authenticated user to a plan (idempotent) |
| `GET /api/my-subscriptions` | Lists all subscriptions of the authenticated user |

All three require a JWT bearer token obtained from `POST /api/authenticate`; the caller's
identity comes from the token, never from request data.

## Layout

```
MaxioBilling/
  MaxioOptions.cs                          Binds the "Maxio" configuration section (4 keys)
  MaxioExceptions.cs                       MaxioBillingException / MaxioConfigurationException
  MaxioModels.cs                           Wire models; JSON names mirror the OpenAPI spec exactly
  IMaxioBillingClient.cs                   The Maxio operations used by the integration
  MaxioBillingClient.cs                    HttpClient implementation built against the spec
  SubscriptionBillingModels.cs             Domain models + ISubscriptionBillingService
  SubscriptionBillingService.cs            Orchestration: ensure customer, idempotent subscribe
  IdentitySubscriberResolver.cs            eShopOnWeb user → Maxio customer identity mapping
  MaxioBillingErrorResults.cs              Maps failures onto HTTP status codes / error bodies
  MaxioBillingServiceCollectionExtensions.cs  AddMaxioBilling(...) DI registration
SubscriptionPlanEndpoints/                 GET /api/subscription-plans (endpoint + DTOs)
SubscriptionEndpoints/                     POST /api/subscriptions, GET /api/my-subscriptions
```

## Contract compliance

The Maxio OpenAPI specification in the repository's `maxio-spec/` folder is the
authoritative contract for every Maxio interaction; the client is hand-written against it
(no codegen). Concretely:

- **Auth** — HTTP Basic per the spec's `BasicAuth` scheme: username = API key, password = `x`.
- **Base address** — `Maxio:BaseUrl` is used verbatim when set; otherwise derived from
  `Maxio:Subdomain` as `https://{subdomain}.chargify.com` (the spec's default production
  server template). For other hosting environments (e.g. EU:
  `https://{subdomain}.ebilling.maxio.com`) set `Maxio:BaseUrl`.
- **Operations used**
  - `GET /product_families/{product_family_id}/products.json` — the family is addressed as
    `handle:{Maxio:ProductFamilyHandle}` (the spec permits the handle format; handles are
    stable across Maxio re-seeds, numeric ids are not). Paginated with `per_page=200`
    (the specification maximum).
  - `GET /customers/lookup.json?reference=...` — customer lookup by application reference.
  - `POST /customers.json` — customer creation (`first_name`, `last_name`, `email`, `reference`).
  - `GET /customers/{customer_id}/subscriptions.json` — a customer's subscriptions.
  - `POST /subscriptions.json` — enrollment (`customer_id` + `product_handle`).
- **Error model** — Maxio's `{"errors": [...]}` bodies are parsed (string entries, attribute
  keyed objects and nested arrays are all handled) and surfaced to callers in the same shape.

## How the pieces fit

- **User ↔ customer mapping** — Maxio is the system of record; no local persistence is
  needed. The Maxio customer `reference` is the authenticated user's account identifier
  (the JWT name claim — e.g. `demouser@microsoft.com`), which the specification documents as
  unique per customer. If several eShopOnWeb deployments share one Maxio site, make the
  identifiers globally unique (or prefix them) to avoid collisions.
- **Idempotency** — `POST /api/subscriptions` never double-enrolls:
  1. the plan handle is validated against the configured product family first (unknown → 404);
  2. the customer is looked up by reference and created only when missing; a concurrent
     create that loses the race (Maxio rejects the duplicate reference with 422) re-fetches
     the winner's customer;
  3. if the user already holds a subscription to the same plan that has not reached an
     end-of-life state (`canceled`, `expired`, `failed_to_create`, `trial_ended`), that
     subscription is returned unchanged (`isNew: false`) instead of creating a duplicate.
     Problem states (`past_due`, `on_hold`, …) also block re-subscription, because Maxio
     documents them as resumable and a second subscription would double-bill.
- **Payment collection** — signups are created with `payment_collection_method: remittance`
  (invoice-based). eShopOnWeb never captures payment methods, and Maxio rejects
  automatic-collection signups whose balance cannot be charged ("No payment method was on
  file"). Remittance is a first-class value of the specification's Create-Subscription
  request; invoices are issued open and settle per the merchant's billing process.
- **Next billing date** — surfaced from the subscription's `current_period_ends_at`, which
  the specification describes as "the end of the current (recurring) period (i.e., when the
  next regularly scheduled attempted charge will occur)".
- **Customer names** — Maxio requires first/last name on customers, but eShopOnWeb profiles
  carry no name fields; they are derived deterministically from the account identifier
  (see `SubscriberNameParser`). The authoritative link is the customer `reference`.
- **Error mapping** — Maxio 422 → 422, unknown plan → 404, Maxio timeout → 504, other
  upstream/transport failures → 502, configuration problems → 500. Error bodies are
  `{"errors": ["..."]}`.

## Configuration

Bind exactly four keys from the `Maxio:` configuration section (never hard-coded, never
committed with values):

| Key | Environment variable | Purpose |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | API key for the Maxio site |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain (base address derivation) |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family holding the plans |
| `Maxio:BaseUrl` | — | Optional verbatim override of the derived base address |

Development setup — load credentials into .NET **user-secrets** (stored outside the
repository; `PublicApi.csproj` declares the `UserSecretsId`):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<your-key>"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "<your-subdomain>"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "<your-family-handle>"
```

`AddMaxioBilling` also falls back to the process environment variables named in the table
above when the `Maxio:` section is not populated (e.g. when running without user-secrets).
Values are read at runtime only; nothing secret is ever written to the repository.

## Tests

- `tests/UnitTests/PublicApi/MaxioBilling/` — client request/response shapes (against a stub
  HTTP handler), orchestration and idempotency rules (NSubstitute), name derivation. No
  network access required.
- `tests/PublicApiIntegrationTests/Subscription*` — endpoint routing, JWT authorization,
  request binding, response shaping and error mapping via `WebApplicationFactory` with the
  billing service replaced by a fake. No network access required.
# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring-subscription billing

`SubscriptionEndpoints/` adds recurring-subscription billing on top of the existing one-time
Catalog → Basket → Order commerce. It is **additive and parallel**: it does not replace the
cart/checkout flow, and it shares no state with it.

**Maxio Advanced Billing is the system of record.** Plans, customers and subscriptions are all
read from and written to Maxio; nothing about them is mirrored into the app database, so there is
no local subscription table to keep in sync and no migration to run.

| Method | Route | Purpose |
| ------ | ----- | ------- |
| `GET` | `/api/subscription-plans` | Lists the plans offered by the configured billing catalog |
| `POST` | `/api/subscriptions` | Enrols the authenticated shopper in a plan |
| `GET` | `/api/my-subscriptions` | Lists the authenticated shopper's subscriptions |

All three require a JWT bearer token, exactly like the rest of this project; the caller's
identity is taken from the token, never from the request body.

### Configuration

Settings are bound from the `Maxio` configuration section. None of the values are hard-coded, so
the same build can target a different Maxio site and a different catalog.

| Key | Source | Purpose |
| --- | ------ | ------- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (HTTP basic auth username) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain, used to derive the API base address |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | — | Optional. Used verbatim as the API base address instead of deriving one from the subdomain |
| `Maxio:PaymentCollectionMethod` | — | Optional. Collection method requested when creating a subscription; defaults to `remittance` |

Credentials belong in **user-secrets** (or the environment), never in `appsettings*.json`:

```shell
dotnet user-secrets set "Maxio:ApiKey" "<your Maxio API key>" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "<your site subdomain>" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<your product family handle>" --project src/PublicApi/PublicApi.csproj
```

`Maxio:PaymentCollectionMethod` exists because Maxio sites normally default to `automatic`
collection, which refuses to create a subscription with a balance unless a payment method is on
file. The plans offered here deliberately do not require a payment method, so a collection method
that does not need one is requested explicitly. Override it if your site's default differs.

### How enrolment stays idempotent

A double-submitted "subscribe" must never create two customers or two subscriptions. Three
mechanisms combine to guarantee that:

1. **A deterministic customer reference.** The Maxio customer reference is derived from the
   authenticated user's name, so the same shopper always resolves to the same Maxio customer.
   Maxio itself enforces uniqueness on that reference.
2. **Read before write.** The customer is looked up by reference before it is created, and an
   existing enrolment in the requested plan is returned instead of creating another one.
3. **A per-customer lock.** Enrolment for a given customer is serialised in-process, so two
   genuinely concurrent requests cannot both pass the "already subscribed?" check.

If a create is rejected because the record already exists, the service re-reads it and succeeds
rather than surfacing the conflict.

Note the third mechanism is per-process. Across multiple instances the first two still hold for
customers, but Maxio does not enforce uniqueness on subscriptions, so a truly simultaneous
subscribe from two different instances could in principle create two enrolments.

### Errors

`Middleware/ExceptionMiddleware.cs` maps billing failures onto meaningful status codes:

| Situation | Status |
| --------- | ------ |
| The requested plan is not in the configured catalog | `400 Bad Request` |
| The billing system is unreachable or rejected the request | `502 Bad Gateway` |
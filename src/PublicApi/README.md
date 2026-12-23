# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring plans, alongside the one-time basket and order flow. Maxio is the system of record; the app stores nothing locally. The API contract is the OpenAPI specification in `maxio-spec/`.

All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Plans (products) in the configured product family |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | Subscribe the caller. `201` when created, `200` with `alreadySubscribed: true` when already held |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first |

### Configuration

| Key | Value |
|-----|-------|
| `Maxio:ApiKey` | API key (secret) |
| `Maxio:Subdomain` | Site subdomain |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of `https://{subdomain}.chargify.com`. EU-hosted sites need it |

Use user-secrets in development (from the repository root), or `Maxio__ApiKey` style environment variables elsewhere:

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<site>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family>" --project src/PublicApi
```

Without these settings the rest of the API works and the subscription endpoints answer `503`.

### Behavior

* **Identity.** The Maxio customer `reference` is `eshoponweb:{user name}`. It is created on first subscribe. Changing a user name would detach that user from their billing records.
* **No duplicates.** A per-user lock serializes requests within one instance. Across instances, Maxio's refusal to reuse a customer or subscription reference does the same.
* **One live subscription per plan.** `canceled`, `expired`, `trial_ended` and `failed_to_create` subscriptions can be replaced; any other state is returned as it is. A user can hold different plans at once; there is no plan change or cancel endpoint.
* **Payment.** No card is collected, so subscriptions are billed by invoice (`remittance`, or `invoice` on legacy Statements sites). Plans that require a payment method are listed but refused with `422`.
* **Errors.** `404` unknown plan, `422` refused by Maxio, `502` Maxio unreachable or failing, `503` rate limited or misconfigured. Reads are retried on transient failures; writes are not.

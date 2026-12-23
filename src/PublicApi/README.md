# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions are an additive capability next to the one-time Catalog → Basket → Order flow. Maxio
Advanced Billing is the system of record: plans and subscriptions are always read from it, and the store only
keeps `BillingClaims` rows (the guard that makes subscribing idempotent).

| Endpoint | What it does |
| --- | --- |
| `GET api/subscription-plans` | The plans of the configured product family (`plans[]`, plus `truncated` when the catalog could not be read completely). |
| `POST api/subscriptions` | Body `{ "planHandle": "<handle from the plans list>" }`. Ensures a Maxio customer exists for the caller and enrolls them. `201` `created`, `200` `already_subscribed` (a repeat or double-click — nothing new is created), `202` `pending` (not confirmed yet; repeat the request, it is never sent twice). |
| `GET api/my-subscriptions` | The caller's subscriptions as Maxio holds them (plan, price, state, next billing date). |

All three require a bearer token from `POST api/authenticate`; who subscribes always comes from the token.

Errors use `{ "StatusCode", "Message", "Code", "Errors" }`: `400` `invalid_request` / `unknown_plan`, `422`
`billing_rejected` (Maxio's own messages in `Errors`), `502` `billing_unavailable`, `503` `billing_busy`,
`504` `billing_timeout`.

### Configuration

Settings are bound from the `Maxio` section. None has a default, and the host refuses to start when a required
one is missing.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the Maxio site. **A secret** — .NET user-secrets, an environment variable (`Maxio__ApiKey`) or a secret store; never a file in this repository. |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | Site subdomain; the API address is derived from it. |
| `Maxio:ProductFamilyHandle` | yes | Handle of the product family whose products are the plans. |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address instead of the one derived from the subdomain. |

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<site subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<product family handle>" --project src/PublicApi
```

### Notes

- No payment method is captured. A plan that does not require one is billed by invoice (Maxio "remittance"
  collection); a plan that requires one is refused by Maxio unless the customer already has one on file.
- One subscription per shopper and plan. The Maxio customer and subscription carry deterministic references
  derived from the buyer id and the plan handle, so the store can always find them again — also after its
  own (in-memory) database was reset.
- `src/MaxioBilling` references the Maxio SDK project that ships with the `maxio-advanced-billing` plugin by
  a machine-local path (see `MaxioBilling.csproj`). On another machine, or in the Docker build, re-point that
  `ProjectReference` at the local copy of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling` project.

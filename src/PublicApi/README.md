# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription endpoints (Maxio Advanced Billing)

`SubscriptionEndpoints` adds recurring-subscription billing alongside the one-time Catalog/Basket/Order flow. Maxio Advanced Billing is the system of record: plans, customers and subscriptions live there and nothing is stored in the eShopOnWeb databases. All three endpoints require a bearer token from `POST /api/authenticate`; the shopper is always the token's user.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Active plans (Maxio products) of the configured product family, cheapest first. |
| `POST /api/subscriptions` | Subscribe the caller to a plan: `{ "planHandle": "<handle from the plan list>" }`. `201` with the new subscription, or `200` with the existing one (`"created": false`) when the caller already has a current subscription to that plan. |
| `GET /api/my-subscriptions` | The caller's subscriptions with plan, price, state and next billing date, newest first. |

### Configuration

Settings are bound from the `Maxio` section. They have no defaults and must not be committed: use user-secrets in development and environment variables (`Maxio__ApiKey`, ...) or a secret store elsewhere.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the Maxio site. |
| `Maxio:Subdomain` | yes, unless `BaseUrl` is set | Site subdomain; the API address is derived from it. |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of deriving one from the subdomain. |
| `Maxio:Environment` | no | `US` (default, `{subdomain}.chargify.com`) or `EU` (`{subdomain}.ebilling.maxio.com`). |
| `Maxio:DefaultPlanHandle` | no | Plan used when a subscribe request names none. Without it `planHandle` is mandatory. |
| `Maxio:PaymentCollectionMethod` | no | Defaults to `remittance` (invoice), because no payment method is captured here. Empty = site default. |
| `Maxio:TimeoutSeconds`, `Maxio:MaxConcurrentRequests`, `Maxio:PlanCacheSeconds`, `Maxio:RateLimitCooldownSeconds` | no | Call timeout (30), concurrent calls (4, Maxio's per-site limit), plan cache lifetime (60) and pause after a 429 (60). |

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<site subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<product family handle>" --project src/PublicApi
```

Until the required settings are present the subscription endpoints answer `503`; the rest of the API is unaffected.

### Behavior worth knowing

- **Identity link.** A shopper maps to one Maxio customer through the customer `reference` `eshop-buyer-<user name>` (the same buyer id baskets and orders use). It is derived, not stored, so it survives restarts - including on the in-memory database, where Identity user ids are regenerated on every start.
- **Idempotent subscribe.** Requests for the same shopper are serialized in-process and check Maxio for an existing customer and current subscription before creating anything. Maxio enforces the rest: customer references are unique, and each create carries a `uniqueness_token` derived from the shopper, plan and subscription history, so an identical request racing through another instance is refused by Maxio (409) and answered with the subscription the winner created.
- **Failures.** Maxio validation errors surface as `422`, an unknown plan as `404`, a duplicate still in flight as `409`, throttling/misconfiguration as `503` (with `Retry-After` when known), an unreachable or failing Maxio as `502` and a timeout as `504`. Only reads are retried; after a write whose outcome is unknown the service reads state back instead of resubmitting.
- **Out of scope.** Payment capture (plans that require a card are listed with `requiresPaymentMethod: true` and refused), cancellation, plan changes, metered usage and webhooks.

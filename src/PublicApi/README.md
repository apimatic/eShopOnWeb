# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring-subscription billing is exposed here as a capability parallel to the one-time
cart/checkout flow. Maxio (Chargify) is the billing system of record:

| Endpoint | Method | Auth | Purpose |
|---|---|---|---|
| `api/subscription-plans` | GET | JWT | Lists the subscription plans (Maxio products) offered by the configured product family |
| `api/subscriptions` | POST | JWT | Idempotently subscribes the authenticated user to a plan (`{"planHandle":"eshop-pro"}` or `{"planId":7130995}`) |
| `api/my-subscriptions` | GET | JWT | Lists the authenticated user's subscriptions (state, plan, price, next billing date) |

Subscribing ensures a Maxio customer exists for the user (looked up/created via the
customer `reference` field, which carries the token's user name), then enrolls them in the
plan. Double-clicking never creates duplicate customers or subscriptions: the service
re-checks the customer's live subscriptions before creating, and every create call carries
a deterministic Maxio `uniqueness_token` (Maxio answers 409 on token reuse).

### Configuration

Settings bind from the `Maxio:` configuration section (no values are hard-coded or
committed). Use .NET user-secrets in Development, e.g.:

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<site API key>"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "<site subdomain>"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "<product family handle>"
# Optional: use this verbatim as the API base address instead of https://{Subdomain}.chargify.com
dotnet user-secrets set --project src/PublicApi "Maxio:BaseUrl" "<https base address>"
```

The implementation lives in `src/Infrastructure/Billing/Maxio` (`MaxioClient`,
`MaxioSubscriptionBillingService`, `MaxioOptions`) and is registered from
`Infrastructure.Dependencies.ConfigureServices`, so both hosts pick it up; only
PublicApi exposes it.


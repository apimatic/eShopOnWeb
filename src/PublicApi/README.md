# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Subscriptions are independent of the basket and order flow. Maxio Advanced Billing owns the catalog, recurring invoices and subscription state. This integration uses **remittance** (invoice collection, not automatic card charges). Only plans with handles that are not archived and do not require a card are offered. Use a sandbox site for development.

### Configuration

Set PublicApi user-secrets in Development, or supply equivalent configuration in the deployment secret store. The `Maxio` section takes precedence over the fallback variables below. Never commit values.

| Configuration key | Fallback environment variable |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional absolute API base instead of the subdomain URL, including any path prefix. HTTPS only except loopback tests. |

To import the three variables into user-secrets from PowerShell at the repository root:

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

### Try it

1. Set `$env:UseOnlyInMemoryDatabase='true'` and `$env:DOTNET_ROLL_FORWARD='Major'`, then `dotnet run --project src/PublicApi --launch-profile PublicApi`. Open `/swagger` on its HTTPS URL.
2. `POST /api/authenticate` with the demo username and password. In Swagger's **Authorize** dialog enter `Bearer ` followed by the returned token. Use a fresh token: these endpoints use the Identity user ID claim, not a storefront cookie or a caller-supplied ID.
3. `GET /api/subscription-plans` and copy a `plans[].handle`. `POST /api/subscriptions` with only `{"productHandle":"<handle>"}`. New enrollment returns `201`; repeating the same plan returns `200` with the existing subscription. Different plans are independent enrollments.
4. `GET /api/my-subscriptions` returns the caller's plans, subscribed prices in cents, currency, state and next assessment time (falling back to the period end). A missing customer returns an empty list without creating anything.

The customer reference is derived from the Identity ID, not email. Use a persistent Identity database for stable accounts: restarting with the in-memory database creates new demo IDs, **not** new versions of the old accounts. Maxio sandbox records survive that restart. Replace the sample app's demo credentials and signing key before production use.

Enrollment checks existing subscriptions, serializes local double-clicks, and sends deterministic [uniqueness tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) across hosts. On ambiguous writes it reads back instead of repeating a POST. If a conflict or timeout remains unresolved, check the account before retrying. A rate limit returns `503` with `Retry-After`. `dotnet test tests/PublicApiIntegrationTests` uses an in-process billing handler and does not contact Maxio.


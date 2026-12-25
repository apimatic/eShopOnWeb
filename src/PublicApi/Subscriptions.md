# Subscription billing (PublicApi)

This is independent of basket checkout. It uses Maxio Advanced Billing's Relationship Invoicing **remittance** collection method. A paid signup produces an invoice, not a card charge or a promise that payment was received. Use a test site for development.

## Configuration

PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` and optionally `Maxio:BaseUrl`. The first three fall back to `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY`, respectively. A base URL overrides site derivation and retains its path prefix. Use HTTPS (HTTP only for loopback test doubles). Sandbox mode belongs to the Maxio site; `MAXIO_ENVIRONMENT` is not a separate API hostname or a switch that makes a live site safe.

To import the three settings from the environment into .NET user-secrets in PowerShell, from the repository root:

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

## Verify

1. In PowerShell, set `$env:UseOnlyInMemoryDatabase='true'` and run `dotnet run --project src/PublicApi --launch-profile PublicApi`. Open `/swagger` on the HTTPS URL printed by PublicApi.
2. `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Use **Authorize** with `Bearer ` followed by the response's `token`. The storefront cookie does not authorize these routes.
3. `GET /api/subscription-plans` returns the site currency and available plans. Check `priceInCents`, `interval` and `intervalUnit`. Copy a `handle`. Archived, card-required and other-family products are not offered.
4. `POST /api/subscriptions` with `{"productHandle":"<copied handle>"}`. Expect `201` with `subscription.plan`, `currency`, `state` and `nextBillingDate` (Maxio `next_assessment_at`, nullable). Repeat: expect `200`, `created: false` and the same subscription ID.
5. `GET /api/my-subscriptions` reads the current records from Maxio. A user without a customer gets an empty list. Run `dotnet test tests/PublicApiIntegrationTests` for offline checks including double-clicks and ambiguous responses.

## Identity and retries

The token's name identifier selects the local Identity account. The customer reference uses its ID, not the mutable email. Identity supplies the email but has no name fields, so required customer names use the generic label “eShop Shopper”. In-memory Identity creates new IDs after a restart; previous Maxio records persist but belong to the old IDs. Keep the same host running during verification. Use persistent Identity storage and replace the reference app's sample JWT signing key and demo credentials before deployment.

There is one enrollment per customer and product handle in the configured family. Repeat requests return its current state, including a canceled state; signup doesn't reactivate, migrate or cancel subscriptions. A local gate serializes double-clicks. Maxio enforces unique customer references, and repeated signup requests use the same top-level `uniqueness_token`. Tokens have finite retention, so requests also check the customer's subscriptions before posting. A conflict alone is not proof of success. After a timeout or unconfirmed conflict, check the account and retry the **same handle**, not a different plan.

Contract references: [family products](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/list-products-for-product-family-input.md), [customers and subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [create subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [safe retries](https://developers.maxio.com/http/getting-started/about-the-api/tips-and-best-practices).

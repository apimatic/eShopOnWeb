# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions (Maxio Advanced Billing)

Subscriptions are independent of checkout. Maxio owns the catalog and subscription state. No billing data or payment details are stored locally. Use a sandbox site and a family of recurring plans that allow signup without a card. Enrollment uses **remittance**: Maxio invoices the shopper rather than automatically charging a card.

### Local setup

From the repository root, import the environment into PublicApi's development user-secrets (PowerShell). No secret belongs in appsettings or a launch profile.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

Explicit `Maxio:` settings take precedence over the three raw environment variables. Optional `Maxio:BaseUrl` replaces the subdomain-derived API address; path prefixes are preserved. Use HTTPS except for loopback test servers. The API key is sent to that address, so only configure trusted destinations. Unconfigured billing returns `503` without disabling catalog or auth endpoints.

### Verify via Swagger

1. Set `$env:UseOnlyInMemoryDatabase='true'` and `$env:DOTNET_ROLL_FORWARD='Major'`. Start `dotnet run --project src/PublicApi --launch-profile PublicApi`. Open `/swagger` at its HTTPS address.
2. `POST /api/authenticate` with username `demouser@microsoft.com` and the `DEFAULT_PASSWORD` from `src/ApplicationCore/Constants/AuthorizationConstants.cs`. In **Authorize**, paste `Bearer ` followed by the response token. A storefront cookie is insufficient. Use a newly issued token containing the Identity user ID.
3. `GET /api/subscription-plans` returns `plans` in the configured family. Use the returned `handle`, not a numeric product ID. Prices are integer cents; `interval` and `intervalUnit` specify the recurrence.
4. `POST /api/subscriptions` with `{"productHandle":"<handle from step 3>"}`. Expect `201` and a `subscription` containing its ID, plan, price, currency, state and `nextBillingAt` (nullable). Repeat to get `200` with the same ID. Unknown/unavailable handles return `404`; malformed input returns `400`.
5. `GET /api/my-subscriptions` returns the shopper's current `subscriptions` from Maxio. A shopper without a Maxio customer gets an empty list; reading the account never creates one.

The immutable Identity ID is the [customer reference](https://ahshaikh.mintlify.app/api-reference/customers/create-customer). In-memory Identity reseeds users with new IDs on restart, so test in a single run. Use persistent Identity and replace the reference app's demo JWT key and accounts before production use.

One enrollment per shopper and product handle is returned, including prior subscriptions that have since stopped. This endpoint does not reactivate subscriptions or change plans. Per-shopper serialization, [Maxio uniqueness tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) and account reads protect against retries. If a write cannot be confirmed, check the account before retrying. Honor `Retry-After` on throttling.

`dotnet test tests/PublicApiIntegrationTests` exercises the HTTP contract with a stub billing handler; it makes no sandbox writes.


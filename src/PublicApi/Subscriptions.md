# Subscription billing in PublicApi

This flow is separate from the basket and order endpoints. Maxio Advanced Billing owns the catalog, customer, subscription, and invoices. Signup creates a recurring **invoice**, not a card payment. An `active` state is not proof that an invoice has been paid.

## Run against a test site

Use a Maxio **test** site with a product family containing a recurring product with an API handle and no required card or shipping address. Set the following outside the repository:

| Configuration | Environment fallback |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional .NET override `Maxio__BaseUrl` |

In Development, the first three settings can be imported once from the environment into PublicApi user-secrets. Run in PowerShell from the repository root:

```powershell
@{ Maxio = @{
    ApiKey = $env:MAXIO_API_KEY
    Subdomain = $env:MAXIO_SITE_SUBDOMAIN
    ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

`Maxio:BaseUrl` replaces the derived `https://{subdomain}.chargify.com/` address, including any base path. Use a trusted HTTPS endpoint (HTTP only on loopback); it will receive the API credential. `MAXIO_ENVIRONMENT` is a region label, not a sandbox switch. The test site's credentials and address determine the target.

1. Start PublicApi. On this checkout, its `PublicApi` launch profile already selects the assigned HTTPS port.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another PowerShell session, authenticate and list plans. Use the HTTPS origin printed at startup if different. The storefront cookie is not a bearer token.

   ```powershell
   $api = 'https://localhost:55943/api'
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Choose a returned `productHandle`. Submit it twice, then check the account:

   ```powershell
   $body = @{ productHandle = (Read-Host 'Product handle') } | ConvertTo-Json
   1..2 | ForEach-Object {
       Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

   A new enrollment returns `201` and `created: true`. Repeating it returns `200`, `created: false`, and the same subscription ID. The account list includes plan, interval, subscribed price in cents, currency, current state and `nextBillingDate` (Maxio's `next_assessment_at`, nullable when no assessment is scheduled). No linked customer means an empty list, not a new customer.

## Behavior and operating assumptions

- The JWT's name identifier resolves an ASP.NET Identity account. The email comes from that account. Identity has no first/last names, so the required Maxio name fields use a neutral shopper label. Sign in again after deploying to get a token with the identifier.
- Both plan listing and signup check the configured family by handle and exclude archived products and products requiring a card or shipping address. This API does not collect payment profiles. Use a catalog intended for invoice signup; on Relationship Invoicing sites it requests `remittance` rather than automatic collection.
- Maxio's unique customer reference is derived from the immutable user ID. A second unique reference binds that identity to one product handle. Do not change those references manually. A different plan is a separate enrollment; a repeat of the same plan returns its current state, even after cancellation. No automatic POST retries. After a timeout, repeat the same request to reconcile by reference. There is no local subscription cache or schema migration.
- In-memory Identity generates **new user IDs on restart**. Old subscriptions remain in Maxio; use persistent Identity storage for durable account linkage. Do not deploy the sample's seeded logins or public JWT signing key to production.
- Errors: `400` missing handle, `401` missing/invalid bearer or account, `404` unavailable plan, `422` rejected enrollment, `502` invalid provider data, `503` billing configuration or availability problem. The provider error body is not returned to shoppers.
- Offline integration tests: `dotnet test tests/PublicApiIntegrationTests`. They exercise real JWT authentication and replace the outgoing HTTP handler, not the billing logic.

## Contract references

[Authentication](https://developers.maxio.com/http/getting-started/authentication) · [Family product listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/list-products-for-product-family-input.md) · [Site](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/site.md) · [Customer lookup, creation and subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md) · [Create subscription and collection method](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription) · [Subscription references](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions) · [Subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md)

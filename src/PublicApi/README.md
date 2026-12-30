# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio Advanced Billing

Subscriptions use PublicApi bearer tokens and run independently of basket checkout. Maxio owns the customer and subscription records. This flow uses **remittance** on a Relationship Invoicing site. Maxio issues recurring invoices and payment is due separately. An active subscription does not prove the invoice is paid.

### Local configuration

Use a Maxio test site. Run this PowerShell from the repository root to copy the three supplied environment settings into the PublicApi user-secrets store.

```powershell
@{ Maxio = @{
    ApiKey = $env:MAXIO_API_KEY
    Subdomain = $env:MAXIO_SITE_SUBDOMAIN
    ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

The `Maxio` section takes precedence over the corresponding environment variables. Optional `Maxio:BaseUrl` replaces the derived site URL and can include a path prefix. Only point it at a trusted server because it receives the API key. Keep the reference app's demo credentials and JWT signing key confined to development.

### Try the flow

1. Start the API in a PowerShell window. Use the PublicApi launch profile for its assigned HTTPS port.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another window at the repository root, authenticate as the demo shopper and list the cardless plans. Prices are in the site's currency in cents. The storefront cookie alone is insufficient.

   ```powershell
   $profileUrls = (Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json).profiles.PublicApi.applicationUrl
   $api = ($profileUrls.Split(';') | Where-Object { $_ -like 'https://*' }) + '/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $auth = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $auth).plans
   $plans | Format-Table
   ```

3. Choose a returned handle and enroll. This creates a real sandbox invoice. Repeat the same POST to verify that the subscription ID stays the same. The first creation returns 201 and a repeat returns 200.

   ```powershell
   $body = @{ planHandle = Read-Host 'Plan handle' } | ConvertTo-Json
   (Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $auth -ContentType application/json -Body $body).subscription
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $auth).subscriptions
   ```

The POST accepts only `planHandle`. Each distinct plan can have one enrollment per shopper. A repeat returns the existing state, including a canceled state. Changing, reactivating and paying subscriptions are separate operations. A missing Maxio customer yields an empty account list. For a timeout or lost response, check the account and repeat the same request if needed.

The customer's reference uses the Identity user ID. The subscription reference is deterministic for that ID and plan handle. With in-memory Identity, restarting the process creates new demo user IDs and the previous sandbox records remain in Maxio. Use persistent Identity for stable account links.

Run `dotnet test tests/PublicApiIntegrationTests` for in-process coverage without sending requests to Maxio.

### Contract references

The integration uses JSON over HTTP with [Maxio Basic authentication](https://github.com/maxio-com/ab-dotnet-sdk/tree/75cfa27875553be321a6a033c4b2b7bc2cad89ad#introduction). The official SDK documents the [family handle and paging inputs](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/doc/models/list-products-for-product-family-input.md), [customer creation, reference lookup and account subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/doc/controllers/customers.md), and [subscription creation](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/doc/models/create-subscription.md).

Maxio describes [unique subscription references](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions#re-run-an-import-file) and [remittance billing](https://docs.maxio.com/getting-started/quick-start-guides/new-user-signups/create-subscriptions-inside-advanced-billing). The [subscription response](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/doc/models/subscription.md) supplies `product_price_in_cents` for the enrolled version and `next_assessment_at` for the next billing date, which can be null.


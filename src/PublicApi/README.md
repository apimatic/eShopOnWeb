# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi handles subscription enrollment separately from basket checkout. Maxio Advanced Billing owns customer records, recurring invoices and subscription state. Enrollment uses manual collection (remittance on Relationship Invoicing sites, invoice on legacy sites). An active subscription does not imply that its invoice has been paid.

### Configuration

Use a sandbox for development. From the repository root, copy the supplied environment variables to the PublicApi development secret store with PowerShell.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

The application also uses these environment variables as fallbacks for absent section keys. Optional `Maxio:BaseUrl` replaces the derived site address, including any path prefix. Only point it at a trusted endpoint since it receives the API key. Leave it unset for the standard site URL. Keep secrets outside the repository.

### Verify from PowerShell

1. Start PublicApi from the repository root. The launch profile selects its assigned HTTPS port.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another terminal at the repository root, sign in and list the eligible plans.

   ```powershell
   $profileSettings = Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json
   $api = ($profileSettings.profiles.PublicApi.applicationUrl -split ';')[0] + '/api'
   $login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Use a listed handle. This creates a real recurring subscription in the configured sandbox.

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   $argsForPost = @{ Uri = "$api/subscriptions"; Headers = $headers; Method = 'Post'; ContentType = 'application/json'; Body = $body }
   $first = Invoke-RestMethod @argsForPost
   $repeat = Invoke-RestMethod @argsForPost
   $first.subscription.id -eq $repeat.subscription.id
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 6
   ```

The first POST returns 201. Subsequent requests for the same shopper and plan return 200 and the existing subscription, including its current state. Each distinct plan is a separate enrollment. Repeating a POST cannot reactivate a canceled subscription. Prices are integer cents in the indicated currency. The next billing date is Maxio's next assessment timestamp and may be null.

All routes require a PublicApi bearer token. Sign in again after upgrading to obtain the Identity user ID claim. The customer reference uses that ID. Identity stores no given or family names, so new customers use the label “eShop Shopper” and the account email. Maxio enforces unique references for customers and subscriptions. After a timeout, check the account or repeat the same request. Account reads consult Maxio directly. In-memory Identity assigns new IDs after a restart, so use a persistent Identity database for continuity.

### Contract and tests

The HTTP client follows Maxio's official [authentication example](https://github.com/maxio-com/ab-dotnet-sdk/tree/main#request-example), [site settings](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/sites.md#read-site), [family catalog](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md#list-products-for-product-family), [customers and customer subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [subscription creation](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/create-subscription.md), [subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md) and [reference uniqueness rules](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions#re-run-an-import-file).

Run `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionTests` for offline coverage. These tests exercise the real HTTP endpoints and replace only the upstream HTTP handler.


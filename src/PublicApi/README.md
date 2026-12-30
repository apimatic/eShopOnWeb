# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Use the PublicApi host and its bearer token for all three routes. Subscriptions are independent of baskets and orders. Maxio supplies the catalog and current subscription details. Prices are integer cents per displayed interval. A billing date can be null while enrollment is pending.

### Build and configuration

Use the .NET 10 SDK to compile the Maxio Advanced Billing plugin's generated SDK. PublicApi targets .NET 8 and references the SDK's netstandard2.0 target. The project locates plugin version 0.1.0 under `CODEX_HOME`. On a different machine or CI runner install the plugin and set the `MaxioSdkProject` environment variable to the absolute path of its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. The SDK source stays in the plugin.

From the repository root, import sandbox credentials once per developer account or after rotation. Restart PublicApi after changing settings.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

The Development host loads user secrets. Other deployments must supply these configuration keys through their secret store or standard .NET double-underscore variables. For an alternate endpoint supply `Maxio:BaseUrl` as an absolute URL, including any path prefix. It replaces the subdomain-derived US endpoint. Use a trusted HTTPS address because the client sends credentials to it. Sandbox selection comes from the supplied site and credentials. The SDK has no sandbox environment switch.

### Verify in PowerShell

1. Start PublicApi in one terminal. The roll-forward setting accommodates a machine with only the .NET 10 runtime.

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another terminal authenticate as the seeded shopper, then inspect available plans.

   ```powershell
   $api = 'https://localhost:18003/api'
   $login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $token = (Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login).token
   $headers = @{ Authorization = "Bearer $token" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Choose an offered handle. The example selects the demo Pro plan. Run the POST twice and compare IDs, then read the account.

   ```powershell
   $handle = ($plans | Where-Object name -eq 'Pro Plan').handle
   $body = @{ productHandle = $handle } | ConvertTo-Json
   1..2 | ForEach-Object {
       Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
   }
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
   ```

4. Stop the host with Ctrl+C. Run the solution tests with the inherited host URLs cleared to prevent test-server HTTPS redirects. The subscription tests use a fake transport and never contact the sandbox.

   ```powershell
   $env:ASPNETCORE_URLS = $null
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet test eShopOnWeb.sln
   ```

### Enrollment semantics

- The POST accepts only `productHandle`. The authenticated Identity user supplies the ID and email. The required customer name defaults to “eShop Shopper” because the local account lacks personal name fields. The cardless flow uses remittance. Enrollment does not establish that an invoice has been paid.
- A successful create returns 201. An existing subscription for the same shopper and handle returns 200 with its current state, including canceled or expired subscriptions. Re-enrollment and plan changes are separate operations outside these endpoints.
- The Identity database reserves each write with a primary key. SQL Server deployments use the included `AddBillingClaims` migration. In-memory mode loses claims and regenerates the seeded Identity IDs on restart. Sandbox records survive, so verify replay in the same run.
- A 202 response indicates an in-flight or uncertain outcome. Read the account again. On a lost response the service searches Maxio immediately and subsequent POSTs recheck before writing. An unresolved claim blocks resending. If it persists, an operator must confirm the outcome with Maxio using the stored reference before releasing the claim. This protects against duplicate billing after a crash.
- Before deploying beyond the reference app, replace its sample JWT signing secret and demo credentials, use durable Identity storage, and review dependency advisories.


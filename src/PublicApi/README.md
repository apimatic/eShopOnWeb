# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the installed Maxio Advanced Billing plugin's .NET SDK. Build with the .NET 10 SDK and run with the ASP.NET Core 8 runtime. The project finds the plugin under `CODEX_HOME` on this machine. Other machines and CI need the plugin installed. Set the `MaxioSdkProject` environment variable to the full path of its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` if the cache location differs.

### Configuration

Development user-secrets are already populated on this machine. To provision a new checkout from the sandbox environment, run this from the repository root in PowerShell.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The three environment variables also supply defaults when the corresponding section keys are absent. The optional `Maxio:BaseUrl` (environment variable `Maxio__BaseUrl`) replaces the SDK's site-derived address, including any path prefix. Only configure trusted HTTPS hosts with real credentials. Sandbox isolation depends on the site and key. The SDK's default region is US. Restart PublicApi after rotating settings.

### Verify in the sandbox

1. From the repository root, start PublicApi with its assigned launch profile.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell window, authenticate and list the available plans. Use the HTTPS port printed by PublicApi if the launch profile changes.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = @{username='demouser@microsoft.com'; password='Pass@word1'} | ConvertTo-Json
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
   $headers = @{Authorization="Bearer $($auth.token)"}
   (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   ```

3. Choose a returned handle. This creates a real sandbox enrollment using remittance billing. The two POSTs should return the same ID. The account should contain one matching plan.

   ```powershell
   $body = @{productHandle='eshop-pro'} | ConvertTo-Json
   1..2 | ForEach-Object {
     Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
   }
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
   ```

4. Stop the host with Ctrl+C. In-memory accounts get new Identity IDs after restart. Sandbox customers and subscriptions remain in Maxio. For persistent deployments the Identity migration adds `BillingClaims` for duplicate protection and recovery.

### API behavior

All three routes require a PublicApi bearer token. The JWT username resolves to the local Identity user. Maxio uses that user's ID as the customer reference and their account email for billing. Identity has no first or last name, so new customers use the display name **eShop Shopper**.

The catalog includes plans from the configured family that support signup without a card or address. A new enrollment returns 201. Repeating a handle returns 200 with the current Maxio record, including its current state even if canceled. Each response includes the plan price in cents, interval, currency when available, and Maxio's next assessment date when scheduled. Remittance creates a balance for collection without capturing a card. An active state alone does not establish payment.

An unavailable handle or unexpected request field returns 400. A validation refusal returns 422. If confirmation is still pending, a 409 directs the caller to check the account. The service checks Maxio after a lost response and periodically reconciles unresolved writes. It never automatically submits a second charge. A claim with no corresponding remote record can be released after 15 minutes and a successful lookup.

To run the offline suite, clear any inherited server URL override in the test shell so TestServer can use its own address.

```powershell
$env:ASPNETCORE_URLS = $null
$env:UseOnlyInMemoryDatabase = 'true'
dotnet test eShopOnWeb.sln
```


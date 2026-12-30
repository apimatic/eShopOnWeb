# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the .NET 10 SDK to build the .NET 8 app and the installed Maxio Advanced Billing plugin's SDK project. If the plugin lives outside the default Codex cache, set the `MaxioSdkRoot` environment variable to the plugin's `sdk/dotnet` directory before restore. Build agents need the plugin too.

Run these commands from the repository root in PowerShell. The first command imports sandbox settings through standard input into the existing PublicApi user-secrets store. Skip it if already configured.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi

$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The site and credentials select the sandbox. The SDK environment selects a hosting region. The default is US. Supply `Maxio:BaseUrl` through configuration (for example `Maxio__BaseUrl` in the environment) to replace the site-derived API address, including any path prefix. Only use a trusted destination since it receives the API key. Restart after changing settings.

### Verify in a second PowerShell window

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = @{username='demouser@microsoft.com'; password='Pass@word1'} | ConvertTo-Json
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
$headers = @{Authorization="Bearer $($auth.token)"}
$catalog = Invoke-RestMethod "$api/subscription-plans" -Headers $headers
$catalog.plans | Format-Table
$handle = Read-Host 'Enter the handle of the plan to enroll in'
$body = @{productHandle=$handle} | ConvertTo-Json
$first = Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
$again = Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
$first.subscription | ConvertTo-Json
$first.subscription.id -eq $again.subscription.id
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json
```

The POST creates a real sandbox enrollment with invoice collection (remittance) and no card capture. Both responses should have the same subscription ID. The account should show one entry for that plan with its price in cents, currency, state and next billing date when scheduled. Only available handles from the configured family are accepted. If `isTruncated` is true the catalog reached its page limit.

The user reference uses the Identity ID. Customer names default to “eShop Shopper” because the Identity model has no personal name fields. Maxio supplies account and price data on each read. A shopper can enroll in multiple distinct plans. A repeat POST for the same plan returns the existing subscription, including its current state. Cancellation and reactivation are outside this flow.

The Identity database records write claims before dispatch. A 409 means confirmation is pending. Check the account before retrying. The recovery worker checks unresolved claims every minute and releases a missing write only after ten minutes and a successful lookup. In-memory mode resets claims and seeded user IDs on restart. Use the existing SQL Server Identity database for durability. Its startup migration adds `BillingClaims`. Protect the JWT signing key and replace the sample accounts before deployment.

### Automated verification

Clear any inherited `ASPNETCORE_URLS` for the in-process test hosts to avoid HTTPS redirects. The billing tests run the plugin SDK against an in-process fake transport without sandbox traffic.

```powershell
Remove-Item Env:ASPNETCORE_URLS -ErrorAction SilentlyContinue
dotnet test eShopOnWeb.sln
```


# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

PublicApi uses the .NET SDK from the installed Maxio Advanced Billing plugin. Use the .NET 10 SDK to build the solution. PublicApi still targets .NET 8. The project reference defaults to the plugin under `CODEX_HOME`. On a different workstation or CI runner, install the plugin and set the `MaxioSdkRoot` environment variable to its absolute `sdk/dotnet` directory before restoring. The published app includes the SDK assembly.

### Configure a sandbox

From the repository root in PowerShell, load the supplied environment variables into the development secret store. Repeat after a credential change and restart PublicApi.

```powershell
@{
    "Maxio:ApiKey" = $env:MAXIO_API_KEY
    "Maxio:Subdomain" = $env:MAXIO_SITE_SUBDOMAIN
    "Maxio:ProductFamilyHandle" = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The `Maxio` configuration section takes precedence over the original environment variables. The optional `Maxio:BaseUrl` (environment variable `Maxio__BaseUrl`) replaces the site URL verbatim. Use only a trusted destination because it receives the API key. Sandbox isolation comes from the site and credentials. The SDK region defaults to US hosting. Use the full URL override for another region.

### Verify

1. Start PublicApi with the assigned launch profile.

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

2. In a second PowerShell window, authenticate and browse plans.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
    @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
```

3. Choose a returned handle. This creates a real sandbox enrollment. Repeat the POST and compare IDs.

```powershell
$body = @{ planHandle = Read-Host 'Plan handle' } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions
```

The JWT identifies the Identity user. Obtain a new token after upgrading. A storefront cookie alone returns 401. The server checks the selected handle against the configured family before writing. Price is in cents per interval. Enrollment uses remittance without a card. A 200 response includes the current state and next assessment date, which can be null. A successful enrollment does not establish that an invoice has been paid.

### Operation

- One enrollment per user and plan. A repeat returns the current Maxio record, including an inactive state. This endpoint does not reactivate a canceled subscription. A simultaneous request may receive 409 while the first is in progress.
- Maxio supplies account data on every read. The Identity database stores a primary-key claim before either create. Use the existing SQL Server Identity database and its `AddBillingClaims` migration for durability across hosts. In-memory mode loses claims and generates new demo user IDs on restart.
- A lost write response triggers an immediate lookup. If the result remains unknown, the claim stays in place. Another POST checks the provider again without duplicating the write. Investigate prolonged conflicts by checking the customer and subscription references before clearing a claim. A definitive validation refusal releases the claim.
- Run `dotnet test eShopOnWeb.sln` for offline coverage. Clear an inherited `ASPNETCORE_URLS` in the test shell to prevent test-host HTTPS redirects. The subscription tests replace the SDK's HTTP transport.


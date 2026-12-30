# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

PublicApi uses the Maxio Advanced Billing plugin's generated .NET SDK. Install the plugin on each build machine. The project reference defaults to the Codex plugin cache under `CODEX_HOME`. If the installation differs, set the MSBuild property or environment variable `MaxioSdkRoot` to the plugin's `sdk/dotnet` directory. The SDK requires the .NET 10 SDK. PublicApi still targets .NET 8.

### Run the sandbox

From the repository root, with the sandbox variables available, save the development settings outside the repository and start PublicApi in PowerShell.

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

The three environment variables are also defaults when the corresponding `Maxio` section keys are absent. The SDK uses its US server template. Optional `Maxio:BaseUrl` replaces that address verbatim, including any path prefix. Only configure a trusted destination because it receives credentials. Restart after changing settings.

### Verify in a second PowerShell window

Use the HTTPS address printed by PublicApi. The example derives it from the assigned port block. Use the demo password from `AuthorizationConstants.DEFAULT_PASSWORD` when prompted.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = @{ username = 'demouser@microsoft.com'; password = Read-Host 'Demo password' -MaskInput }
$session = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body ($login | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($session.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$selection = @{ planHandle = Read-Host 'Plan handle' } | ConvertTo-Json
$enrolled = Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $selection
$enrolled | ConvertTo-Json -Depth 4
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

The POST creates a real sandbox enrollment with remittance invoicing. No card is collected. The shopper's Identity ID and account email come from the server. The profile has no name fields, so new customers use the display name “eShop Shopper”. Prices are integer cents. The subscribed price takes precedence over the current catalog price, and the next billing date comes from Maxio's next assessment or the scheduled period end for active subscriptions. If Maxio has supplied neither date after a refresh, the date remains null.

Repeat the POST with the same handle to retrieve the same subscription. Another handle creates a separate enrollment. A concurrent request or uncertain outcome can return 409 while confirmation is pending. Account reads always query Maxio. Invalid selections return 400, provider validation failures return 422 and upstream errors return 502, 503 or 504.

### Persistence and tests

SQL Server deployments use the Identity migration `AddBillingClaims`. The claim key combines the configured site and the deterministic customer or subscription reference. Unknown writes are checked immediately and by a background worker. A reservation with no confirmed provider record expires only after 24 hours and a successful lookup showing absence. The worker never creates subscriptions.

The in-memory provider loses both user IDs and claims on restart. A newly seeded demo login is a new identity even though it has the same email. Prefer a persistent Identity database outside local testing. Replace the reference application's demo signing key and demo accounts before deploying to real shoppers.

The integration tests use a simulated transport and require no sandbox credentials. Clear inherited listening URLs in the test shell to avoid HTTPS redirects in the existing test hosts.

```powershell
$env:ASPNETCORE_URLS = $null
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet test eShopOnWeb.sln
```


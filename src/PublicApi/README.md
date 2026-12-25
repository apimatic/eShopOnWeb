# Public API

The subscription endpoints use the Maxio Advanced Billing SDK shipped with the installed plugin. The project defaults to the plugin path next to this checkout; elsewhere set the MSBuild property `MaxioSdkPath` to the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` (for example, `dotnet build -p:MaxioSdkPath=<path>`). The plugin must be installed on build and CI machines; the SDK is not copied into this repository.

## Run the sandbox

In PowerShell, with the supplied sandbox environment variables set:

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
dotnet dev-certs https --check --trust
$env:ASPNETCORE_URLS = "https://localhost:$env:APP_PORT_BLOCK_BASE"
dotnet run --project src/PublicApi --no-launch-profile
```

In another PowerShell window, authenticate with the development seed user, list plans, select a handle, subscribe and read the account:

```powershell
$base = "https://localhost:$env:APP_PORT_BLOCK_BASE"
$login = Invoke-RestMethod -Method Post "$base/api/authenticate" -ContentType 'application/json' -Body (@{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
$plans.plans | Format-Table
$handle = ($plans.plans | Where-Object handle -eq 'eshop-pro').handle
$body = @{ productHandle = $handle } | ConvertTo-Json
Invoke-RestMethod -Method Post "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $body
Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
```

For another catalog, choose a handle returned by the plans endpoint. Repeating a request for the same user and plan returns the existing subscription. A `202` means the outcome is still being reconciled; a background worker and subsequent requests look it up by reference without sending another create. A `422` indicates a rejected enrollment. If the plans response says `incomplete`, the page cap prevented a complete catalog read and enrollment is refused. A request exceeding its time budget returns `504`; an enrollment could still be pending. Subscription prices are cents in the returned currency. The flow uses **remittance** collection: it creates an invoice/balance rather than charging a card.

## Configuration and deployment

The `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` and optional `Maxio:BaseUrl` settings use normal .NET configuration. The three supplied `MAXIO_*` variables above are fallbacks when their section keys are absent. `Maxio:BaseUrl`, when set, overrides the derived US site URL; use `Maxio__BaseUrl` as the standard environment variable form. The SDK has no sandbox environment selector: use sandbox site credentials and URL for development. Restart after rotating credentials.

Claims are inserted in the Identity database before provider writes, and the Identity migration creates their table. Production must use a persistent shared SQL Server Identity database; the in-memory mode is for development and loses claims and seeded identities on restart. Unresolved writes remain blocked until their reference can be found or an operator verifies and resolves the provider outcome; they are never blindly resent. The background reconciler checks pending claims every 30 seconds, up to 100 per pass.

Outside development, set a strong, private `Jwt:SigningKey` (at least 32 UTF-8 bytes) through a secret provider, consistently for PublicApi and Web. PublicApi refuses to start without it. Development retains the reference app's public example key; never use that key in production. New demo accounts are seeded only in development; remove or secure any previously seeded accounts in existing production databases. Existing orders and checkout are independent of subscription billing.

# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Subscription endpoints require the PublicApi bearer token. `GET /api/subscription-plans` lists active products in the configured family that do not require a card. `POST /api/subscriptions` takes `{"planHandle":"eshop-pro"}`. `GET /api/my-subscriptions` reads the caller's subscriptions from Maxio. Prices are in cents. Signups use remittance/invoice collection: an active subscription does not mean the invoice has been paid.

Maxio settings are `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`. The override is the complete API base address; without it the US site address is derived from the subdomain. Set it for a different endpoint such as an EU-hosted site. Use HTTPS and a trusted endpoint because the Maxio API key is sent to that address. Never put credentials in the repository.

For local PowerShell, save the supplied sandbox settings outside the repository:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

The existing token issuer and PublicApi now require the same private `Jwt:SigningKey` (at least 32 bytes); the old embedded sample key is no longer used. Generate it once and save it for both hosts:

```powershell
$jwtKey = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
dotnet user-secrets set 'Jwt:SigningKey' $jwtKey --project src/PublicApi
dotnet user-secrets set 'Jwt:SigningKey' $jwtKey --project src/Web
```

In another terminal, start PublicApi using the assigned port block:

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
dotnet run --project src/PublicApi --no-launch-profile
```

Verify in a second terminal:

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body (@{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = Invoke-RestMethod "$api/subscription-plans" -Headers $headers
$plans
$body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Method Post -ContentType 'application/json' -Headers $headers -Body $body
Invoke-RestMethod "$api/subscriptions" -Method Post -ContentType 'application/json' -Headers $headers -Body $body
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
```

The two signup responses should have the same subscription ID. Select a handle from `$plans` when using a different catalog. An anonymous call must return 401. The HTTPS development certificate must be trusted (`dotnet dev-certs https --check --trust`).

For durable deployments, use the existing SQL Server identity database and its migrations, share that database across API instances, and configure `Jwt:SigningKey` securely for both hosts. Demo accounts are only seeded in Development and Docker environments; remove or secure any previously seeded demo accounts before exposing an existing database. The in-memory database is for development only: it loses users and signup reservations on restart. Repeated signup for the same user and plan returns the original subscription, including if it has subsequently been canceled.

A signup reservation is saved before the Maxio request. If its outcome is uncertain, retries reconcile by subscription reference and return 409 until a matching subscription appears; they do not submit another signup. Operations should investigate unresolved reservations in `SubscriptionSignups` and Maxio before taking corrective action. Maxio's [duplicate-prevention documentation](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) describes the limited token window and ambiguous outcomes.


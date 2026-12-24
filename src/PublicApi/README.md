# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

This is separate from basket checkout. PublicApi uses the operations and schemas in `maxio-spec/maxio/openapi.yaml` and `maxio-spec/maxio/components/`. The site must support Relationship Invoicing. Enrollment uses `remittance` (invoiced, not automatically paid) and doesn't collect cards or addresses. Offer plans suitable for this flow; the price shown is the recurring product price in integer cents, not a quote for taxes, setup charges or metered usage.

### Sandbox setup (PowerShell, from the repository root)

Use the sandbox environment variables to populate the **PublicApi** development secret store. The server template uses the site subdomain, not `MAXIO_ENVIRONMENT`. An optional `Maxio:BaseUrl` overrides the server, including any path prefix. Use only a trusted HTTPS host (HTTP is permitted on loopback for tests); the provider key is sent to that address.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

### Verify from a second PowerShell terminal

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{Authorization = "Bearer $($login.token)"}
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$body = @{productHandle = (Read-Host 'Enter a listed handle')} | ConvertTo-Json
1..2 | ForEach-Object {
    $result = Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
    $result.subscription | ConvertTo-Json -Depth 4
}
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
```

A new enrollment returns 201; a replay returns 200 with the same subscription ID. Account reads query Maxio for the JWT user's customer and configured family; a missing customer yields an empty list. Input is a product handle only. Blank/extra fields return 400, unavailable handles 404, provider validation failures 422, and upstream problems 502/503/504. After an uncertain outcome, read the account before retrying.

The customer reference uses the immutable Identity user ID, not an email address. The sample account has no personal-name fields, so Maxio receives a neutral account label. Enrollment is serialized per shopper (SQL Server application lock, or process-local locks in memory). An existing subscription for the same plan is returned even if it has ended; reactivation and cancellation are separate lifecycle operations. In-memory Identity creates **new user IDs on restart**; use the existing persistent Identity database for durable accounts. Maxio sandbox records survive host restarts. Use fresh JWTs from `/api/authenticate` with the user ID claim. Replace the sample app's development signing key and seeded credentials before any production deployment.

Run `dotnet test tests/PublicApiIntegrationTests` for offline coverage. The subscription tests replace the Maxio HTTP transport and do not require secrets.


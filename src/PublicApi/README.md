# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing directly, separately from Basket and Order. The wire contract is `maxio-spec/maxio/openapi.yaml` and its referenced schemas. No additional database or service is needed.

### Local sandbox (PowerShell, from the repository root)

The first step is only needed when setting up or changing sandbox credentials. Keep values out of tracked configuration. The `Maxio` section takes precedence over the corresponding raw environment variables. `Maxio:BaseUrl` is optional; set it to override the entire site base address (including any path prefix). Use HTTPS except for loopback tests.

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

In another PowerShell terminal, use the HTTPS address printed at startup:

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$body = @{ productHandle = (Read-Host 'Choose a productHandle from the list') } | ConvertTo-Json
(Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body).subscription
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions
```

- Only JWT bearer credentials are accepted. The shopper ID and email come from ASP.NET Identity, not the request. Maxio requires first and last names, so the app supplies a neutral label because these accounts have no personal names.
- The list contains unarchived, handle-addressable plans in the configured family that don't require a card. Prices are integer cents in the site's currency. Enrollment uses `remittance` (invoice collection, not an automatic card payment). Subscription price, currency, state and nullable `nextBillingDate` come from Maxio, not the current catalog or a calculated interval.
- A first enrollment returns **201**. Repeating the same shopper/plan returns **200** with the existing record, including its actual state. A different handle is a separate enrollment; cancellation, reactivation and plan changes are not part of this endpoint. Reads never create a customer.
- Maxio customer references are based on Identity IDs. Demo accounts have stable IDs across in-memory restarts. The server serializes concurrent enrollments per shopper within a process, sends a deterministic subscription reference, and rechecks Maxio on conflicts. No local success cache or automatic POST retries. After a timeout, check `my-subscriptions` before retrying.
- Invalid selections return **400**, missing/invalid JWTs **401**, rejected enrollments **422**, unexpected provider responses **502**, and unavailable billing **503**. No Maxio error bodies or credentials are returned.

The integration tests use a fake HTTP handler, not the sandbox: `dotnet test tests/PublicApiIntegrationTests`. As with the rest of this reference app, replace the development JWT signing key and demo identities before production deployment.


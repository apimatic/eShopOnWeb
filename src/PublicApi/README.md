# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Maxio Advanced Billing owns the plan catalog and subscription state. Subscription enrollment uses invoice (remittance) billing, not card capture or basket checkout. Use a test site for development. PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` from configuration, falling back to the corresponding environment variables below. `Maxio:BaseUrl` is optional and replaces the derived site URL, including any path prefix. Use HTTPS except for loopback tests. Never send credentials to an untrusted override.

From the repo root in PowerShell, with the sandbox variables already set:

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In a second PowerShell window, use the HTTPS address from the startup output. Swagger is at `/swagger`.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (@{
  username = 'demouser@microsoft.com'; password = 'Pass@word1'
} | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$handle = Read-Host 'Choose a productHandle from the list'
$body = @{ productHandle = $handle } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

- All three endpoints require PublicApi bearer authentication. Use a fresh login: the JWT includes the Identity user ID. Neither identity nor price comes from the request body.
- Plans expose the recurring price in integer cents and the billing interval. Only unarchived, handle-addressable products in the configured family that don't require a card are offered. The subscription includes currency, state and `nextBillingAt` (scheduled period end, falling back to the next assessment; nullable).
- Creation returns `201`; repeating the same request returns `200` with the existing subscription. Different plans can be held simultaneously. Missing handles return `400`, unavailable plans `404`. On `409` or a gateway error check `my-subscriptions` before retrying. A provider rate limit pauses requests for two minutes.
- The Identity ID is the unique Maxio customer reference. Maxio requires first/last names; this sample uses a generic shopper label because Identity only has email. Use persistent Identity storage outside local testing: the in-memory seed generates new IDs after restart. Sandbox subscriptions persist even after the app stops. Replace the reference app's demo credentials and JWT signing key before production deployment.
- `dotnet test tests/PublicApiIntegrationTests` uses a fake billing handler, not sandbox credentials.

API references: [products](https://ahshaikh.mintlify.app/api-reference/products/list-products), [customer lookup](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference), [customer creation](https://ahshaikh.mintlify.app/api-reference/customers/create-customer), [subscription creation](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions), [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention).


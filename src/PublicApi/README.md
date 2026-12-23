# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for plan discovery, enrollment and account reads.
These routes require a PublicApi bearer token. They do not use the storefront cookie,
basket or order tables.

### Configure a sandbox

Run from the repository root in PowerShell with the sandbox variables supplied.
Skip the first command if PublicApi user-secrets are already populated.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The three environment variables also serve as fallbacks for missing section values.
Set `Maxio:BaseUrl` (environment variable `Maxio__BaseUrl`) to override the API
address, including any path prefix. Use HTTPS with real credentials. Development
requires Maxio to report a test site before listing plans or enrolling a shopper.
The region variable `MAXIO_ENVIRONMENT` is separate from the four configuration keys.

### Verify with PowerShell

1. Open a second PowerShell window at the repository root. Authenticate and list plans.

```powershell
$profileSettings = Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json
$api = ($profileSettings.profiles.PublicApi.applicationUrl -split ';')[0] + '/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json `
    -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
```

2. Select a returned handle. Run the POST twice to verify that both responses contain
   the same subscription ID. The first enrollment returns 201 and a repeat returns 200.

```powershell
$body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
1..2 | ForEach-Object {
    Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers `
        -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
}
```

3. Read the account and compare the ID, plan, recurring price in cents, currency,
   state and next billing timestamp. A shopper without subscriptions gets an empty list.

```powershell
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

### Behavior

- Use a fresh token from `POST /api/authenticate`. The immutable Identity ID in the token
  becomes the Maxio customer reference. The account supplies the email. Since the sample
  has no first and last name fields, Maxio receives the display name “eShop Shopper”.
  In-memory Identity generates new IDs on restart. Keep the same process running for
  this check. Persistent Identity preserves the link across restarts.
- Only unarchived products with handles in the configured family that permit cardless
  signup are offered. Enrollment uses remittance invoicing for manual payment.
  No payment card is collected. Each shopper may hold different plans concurrently.
- A per-shopper lock serializes local submissions. Customer reference lookup, current
  subscription checks and deterministic Maxio uniqueness tokens protect retries across
  instances. Canceled, expired and failed signups allow a new enrollment.
- Account reads use the subscription's recurring price and next assessment time,
  falling back to the product price and current period end if absent. Dates may be null.
  A 409 signals an unresolved enrollment. Check the account before trying again.
  A 503 indicates unavailable billing, including a pause after provider rate limiting.
- Run `dotnet test tests/PublicApiIntegrationTests` for isolated HTTP tests with a
  simulated billing provider. These tests make no sandbox writes.


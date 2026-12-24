# Subscription billing (PublicApi)

Subscription enrollment is separate from the basket and order pipeline. Maxio is authoritative for plans, prices, state and next assessment. There is no payment capture here: only plans not requiring a card are offered, with remittance collection. An active subscription is not proof of payment.

## Build and configure

Use the .NET 10 SDK (the app still targets .NET 8). The SDK project comes from the installed `maxio-advanced-billing` plugin, **not NuGet**. The default layout is `../marketplace/plugins/maxio-advanced-billing` relative to the repository root. On another workstation or CI, install the same plugin and set the `MaxioPluginRoot` environment variable to its absolute directory containing `sdk/dotnet` before restoring. No SDK sources are vendored.

From the repo root in PowerShell, with the sandbox environment variables available:

```powershell
@{
  'Maxio:ApiKey'              = $env:MAXIO_API_KEY
  'Maxio:Subdomain'           = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The three section settings take precedence over the corresponding raw environment variables. `Maxio:BaseUrl` (environment `Maxio__BaseUrl`) optionally replaces site derivation, including any path prefix. Use only trusted HTTPS destinations or loopback HTTP for local tests: the target receives the credential. Select the sandbox by site and key, not by an additional environment setting. Restart after rotating settings. Do not use the reference app's demo users or sample JWT signing key in production.

## Verify with a shopper

In a second PowerShell window, use the PublicApi HTTPS URL printed at startup:

```powershell
$api = 'https://localhost:55743/api'
$login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
$headers = @{ Authorization = "Bearer $($auth.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$body = @{ productHandle = (Read-Host 'Enter a listed handle') } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 6
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 6
```

- All three endpoints require a fresh PublicApi bearer token containing the Identity user ID. No client-provided customer, user, price or family is accepted. The customer uses the Identity email and the generic display name “eShop Shopper” because this app does not collect personal names.
- Choose a plan explicitly. `priceInCents` is the recurring plan price, `interval` and `intervalUnit` its cadence. `nextBillingDate` is the provider's next assessment timestamp and can be null, e.g. while pending.
- Repeating the POST returns the same enrollment, not a new one. There is one enrollment per user and plan handle, including historical states; cancellation and re-enrollment are not part of this API. A different offered handle can be enrolled separately.
- HTTP 202 means an in-flight or uncertain create. Check the account and repeat the same selection to reconcile. Writes are never automatically resent. If no provider result ever appears, resolve the outcome with the billing operator before clearing a stuck claim. Do not delete claims on a timer.
- The existing Identity database stores primary-key claims and provider IDs, not a copy of billing state. Use the existing SQL Server migration path for persistence and coordination between instances. In-memory mode loses both claims and seeded user IDs on restart. A new demo identity is not linked to a previous one by email.

For offline tests, unset inherited `ASPNETCORE_URLS` in the test shell to avoid redirecting TestServer requests, then run `dotnet test eShopOnWeb.sln`. The subscription tests use synthetic settings and a fake transport underneath the real SDK.

# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

This is a separate, JWT-only billing flow. It does not use the cart or create an order. Maxio holds the actual subscription. The shopper selects one handle at a time, and can subscribe to different plans. Repeating the same selection returns the existing subscription, even if its state has since changed. This is not a reactivation or plan-change API.

### Run locally (PowerShell, from the repository root)

Use the .NET 10 SDK and the ASP.NET Core 8 runtime, or set `$env:DOTNET_ROLL_FORWARD='Major'` if only the newer runtime is available. Install the `maxio-advanced-billing` plugin on developer and CI machines. The adapter builds against the plugin's generated project in place. If the plugin isn't under `../marketplace/plugins`, set `MaxioSdkProject` in the build environment to the absolute path of its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.

For a fresh developer profile, check that the site and key are for the sandbox, then import them once without printing their values:

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The host reads the `Maxio` section. The three settings above are required. Optional `Maxio:BaseUrl` overrides the SDK's site address, including any path prefix. Only use a trusted HTTPS endpoint (HTTP is allowed for loopback testing); it receives the credentials. The default SDK region is US. A sandbox is selected by its site and credentials, not by a separate sandbox switch. Restart after changes. Outside Development supply the section via the deployment secret store or `Maxio__...` environment variables.

```powershell
$env:UseOnlyInMemoryDatabase='true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell window use the HTTPS address printed by PublicApi:

```powershell
$api = 'https://localhost:56243/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (@{
  username='demouser@microsoft.com'; password='Pass@word1'
} | ConvertTo-Json)
$headers = @{Authorization="Bearer $($login.token)"}
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$body = @{productHandle=(Read-Host 'Enter an offered handle')} | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

The POST creates a real sandbox subscription using **remittance** (invoice the balance, no payment method collected). `200` returns `subscription`; repeat the POST and check that its ID is unchanged. `202` means the outcome is pending, not a second confirmed subscription. Check `my-subscriptions` and repeat the same selection to resume after a customer-only operation. `400` indicates an invalid selection. Prices are integer cents per stated interval. `nextBillingDate` is the regular period boundary, while `nextAssessmentAt` may reflect a retry; either may be null. Account reads reflect the provider's current state.

### Operations

- Use persistent Identity and Catalog databases in deployment. In-memory restarts regenerate demo account IDs and discard local claims, **not** sandbox records. Replace the reference app's demo JWT signing secret and seeded credentials before exposing the host.
- `BillingClaims` records attempt ownership and provider IDs, not prices or status. The catalog migration creates the claim table. A worker rechecks unresolved attempts with backoff and never resends a create. Investigate persistent unresolved-attempt logs using the attempt ID and stored reference. Never clear an ambiguous claim without verifying the absence of the corresponding provider record.
- The sample account model has no given/family names, so the customer display name is “eShop Shopper”; matching uses a reference derived from the immutable account ID, not name or email.
- Automated tests use an isolated SDK transport and synthetic settings. Clear inherited `ASPNETCORE_URLS` for in-process test hosts before running `dotnet test eShopOnWeb.sln`.


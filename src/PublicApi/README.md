# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

The API uses Maxio Advanced Billing for the product catalog and live subscription details. It does not create a basket or order. Only unarchived, card-optional plans in the configured family are offered. New subscriptions use remittance (invoiced billing), **not** card charging or proof of payment. The site must support remittance.

### Build and configuration

Use the .NET 10 SDK for the plugin and the .NET 8 ASP.NET Core runtime for the app (or set `DOTNET_ROLL_FORWARD=Major` if needed). Infrastructure references the plugin's unpublished SDK project in place. On another checkout or CI runner install the same plugin and set the `MaxioSdkProject` environment variable to the absolute path of its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` if it is not in the adjacent marketplace directory. A checkout alone does not contain the SDK.

From the repo root in PowerShell, with credentials for the **sandbox** site (verify the site and `MAXIO_ENVIRONMENT` before running):

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi

dotnet build eShopOnWeb.sln
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi --no-build
```

No additional environment selector is used. `Maxio:BaseUrl` optionally replaces site derivation; supply a trusted absolute HTTPS base address (HTTP only for loopback tests). The SDK sends credentials to that address. Production should use a protected configuration provider for the same keys. Restart to rotate credentials. Use a durable shared catalog database and apply `AddBillingClaims` in production; the in-memory provider loses users and claims at shutdown, **not** the sandbox records. As with the rest of this reference app, replace the sample JWT signing key and demo accounts before deployment.

### Verify from a second PowerShell terminal

Use the HTTPS port from the PublicApi launch profile, not the storefront. Sign in again after updating the API so the token includes the stable Identity user ID. Do not log the bearer token.

```powershell
$api = 'https://localhost:55443/api'
# Demo password: DEFAULT_PASSWORD in src/ApplicationCore/Constants/AuthorizationConstants.cs
$login = @{ username = 'demouser@microsoft.com'; password = (Read-Host 'Demo password') } | ConvertTo-Json
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
$headers = @{ Authorization = "Bearer $($auth.token)" }
$plans = Invoke-RestMethod "$api/subscription-plans" -Headers $headers
$plans.plans
$handle = Read-Host 'Enter the productHandle shown for the desired plan'
$body = @{ productHandle = $handle; firstName = 'Demo'; lastName = 'Shopper' } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions
```

First and last names are required only when creating a billing customer. Email and account identity come from Identity, not the POST body. The plan price is in site-default cents; the confirmed price and currency are those on the subscription. `nextBillingAt` is the provider's next assessment (possibly a retry), or null if none is scheduled.

- Repeat the POST: a new enrollment is `201`; the same account and plan return `200` with the same ID. A different plan is a separate subscription, not an upgrade. No cancellation or restart of a terminal subscription is performed.
- `202` means another signup is in flight or Maxio's response was inconclusive. Check `pending` and `subscriptions` on the account. The worker reconciles **only by reading**; if only customer creation completed, submit the plan again. Investigate persistent pending alerts against Maxio before clearing any claim; never retry an uncertain charge by deleting a row blindly.
- All three endpoints require a bearer token. An invalid plan is `400`, a rejected signup `422`, and a binding conflict `409`. Never subscribe from a catalog where `isTruncated` is true.
- Offline regression tests: `dotnet test eShopOnWeb.sln`. For this machine's in-process test hosts, set `$env:ASPNETCORE_URLS = 'http://localhost:55444'` in the test terminal to prevent an ambient HTTPS redirect from discarding test authorization headers. Subscription tests stub the SDK transport; they never require live credentials.


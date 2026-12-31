# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

All three routes require a PublicApi bearer token. The API resolves the shopper from ASP.NET Identity and reads prices, states and billing dates from Maxio. Basket and checkout remain independent.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains available handles, names, prices in cents and billing intervals in the configured family. `isTruncated` indicates the 50-page safety limit. |
| `POST /api/subscriptions` | Send only `{"productHandle":"<listed handle>"}`. Returns `subscription` and `created`. The handle is checked against a fresh catalog read. |
| `GET /api/my-subscriptions` | `subscriptions` contains the shopper's plans, currency, state and next billing date. The date can be null if Maxio reports no next assessment. |

The API uses remittance for cardless invoicing. An active subscription does not confirm payment. This sample uses the customer's Identity email and the display name “eShop Shopper” because the account has no first or last name fields.

### Setup

Use the .NET 10 SDK and install the Maxio Advanced Billing plugin on each build machine, including CI. PublicApi references the SDK project in place. If the plugin is outside the default Codex cache path, set the `MaxioSdkProject` environment variable to the full path to `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before building.

From the repository root in PowerShell, import the sandbox settings once per developer account. Skip this step if already configured.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The SDK defaults to US hosting. The site and credentials select the sandbox. For a different API address, set `Maxio:BaseUrl` in configuration or `Maxio__BaseUrl` in the environment. This replaces subdomain resolution and preserves any path prefix. Use only a trusted HTTPS endpoint outside local testing because it receives the credentials. Restart after changing settings.

### Verify in the sandbox

1. Run PublicApi in one PowerShell window. Keep the same process running throughout the check. In-memory Identity creates new user IDs on restart and loses billing claims. Sandbox records persist.

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell window, authenticate and list plans. Enter the seeded demo password from `AuthorizationConstants.DEFAULT_PASSWORD` in [AuthorizationConstants.cs](../ApplicationCore/Constants/AuthorizationConstants.cs).

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $credentials = @{ username = 'demouser@microsoft.com'; password = Read-Host 'Demo password' } | ConvertTo-Json
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $credentials
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Choose a listed handle. The first POST creates a real sandbox enrollment. The second should return the same ID and `created = false`.

   ```powershell
   $handle = Read-Host 'Plan handle'
   $body = @{ productHandle = $handle } | ConvertTo-Json
   1..2 | ForEach-Object {
     Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

4. Stop PublicApi with Ctrl+C. Run the offline suite with `$env:DOTNET_ROLL_FORWARD = 'Major'`, `Remove-Item Env:ASPNETCORE_URLS -ErrorAction SilentlyContinue`, then `dotnet test eShopOnWeb.sln`. Clearing inherited host URLs avoids HTTP redirects in the in-process tests.

### Duplicate requests and recovery

Each account can enroll once per product handle. A repeat returns the current subscription even if its state changed. The Identity database migration adds a primary key claim per site and customer, and another per site, customer and plan. Use a shared durable Identity database across instances. The repository's demo credentials and signing key must be secured before production deployment.

An overlapping request can return HTTP 409 while Maxio confirms the first request. A lost write response triggers an immediate lookup. Later account reads and enrollments reconcile pending claims when Maxio shows the record. A definitive rejection releases the claim. If confirmation never arrives, the claim stays blocked to prevent a second bill. Investigate the provider history before manually clearing a pending claim. HTTP 400 indicates invalid input, 422 a rejected enrollment or profile, and 502–504 provider or connectivity failures.


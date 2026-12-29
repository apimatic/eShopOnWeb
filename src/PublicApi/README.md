# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the Maxio Advanced Billing plugin's local .NET SDK project. Install the plugin on build agents and developer machines. The default path uses `CODEX_HOME`. Set the `MaxioSdkRoot` environment variable to the plugin's absolute `sdk/dotnet` directory if installed elsewhere. Build with the .NET 10 SDK.

The host validates the following settings at startup. Use separate credentials for the sandbox and production. Restart after rotation.

| Configuration | Source or behavior |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional full API base address including any path prefix. Overrides the SDK's default US site address. Use HTTPS for remote services. |

Development reads PublicApi user-secrets. Explicit section settings take precedence over the fallback variables above. The SDK has no separate sandbox environment. The site and credentials determine the destination.

### Verify in PowerShell

From the repository root, start the API in one terminal. This example uses port offset 13 within the assigned block.

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 13)"
dotnet run --project src/PublicApi --no-launch-profile
```

In another terminal, authenticate and browse the available products. The Web cookie alone cannot authorize these requests.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 13)/api"
$credentials = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' }
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body ($credentials | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
$catalog = Invoke-RestMethod "$api/subscription-plans" -Headers $headers
$catalog.plans | Format-Table
```

Use a returned product handle. The next requests create a real sandbox enrollment. Each successful response should have the same ID, plan, price in cents, state and next billing date. A concurrent request may return 409 while the first is in progress.

```powershell
$handle = Read-Host 'Product handle'
$body = @{ productHandle = $handle } | ConvertTo-Json
1..2 | ForEach-Object {
    Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
}
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
```

### Behavior and operations

- The configured family supplies the available plans. Archived products and those requiring card entry are excluded. A listing with `isTruncated` set to true hit the 10,000-product safety limit.
- Enrollment uses remittance. Maxio invoices the balance without an immediate card charge. An active subscription does not prove payment. The account view shows the subscribed price and Maxio's next assessment time, which may be null.
- The JWT's Identity ID is the customer reference. Identity lacks name fields, so new customers use the email local part and “Shopper”. A repeat enrollment returns the existing subscription in its current state. Different plans can coexist. Cancellation and reactivation are outside this flow.
- The catalog database holds write reservations. Every account read queries Maxio. If a write loses its response, PublicApi checks Maxio before responding. An unresolved write returns 503 and stays reserved. A background service checks pending reservations every minute and releases one after 15 minutes only when a fresh lookup confirms absence.
- In-memory restarts erase local reservations and regenerate the demo users' IDs. The sandbox retains previous records. Use the existing SQL Server configuration for durable Identity IDs and reservations. The catalog migration adds only `BillingClaims`. Replace the reference app's sample JWT signing key and demo credentials before deployment.
- For offline tests, set `DOTNET_ROLL_FORWARD=Major` on this machine, clear any inherited `ASPNETCORE_URLS` in the test shell and run `dotnet test eShopOnWeb.sln`. The subscription tests use the real SDK with a stub HTTP handler.


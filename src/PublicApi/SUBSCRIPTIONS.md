# Subscription billing

The PublicApi endpoints require its bearer token: `GET /api/subscription-plans`, `POST /api/subscriptions` with `{"productHandle":"..."}`, and `GET /api/my-subscriptions`. Amounts are in minor currency units. `nextBillingAt` is the end of the current billing period. The account response is read from Maxio. Lists include `truncated` when the 2,000-item limit is reached; enrollment is unavailable if the plan list is truncated.

Enrollment uses the site's invoice collection method (`remittance` on relationship-invoicing sites, `invoice` on legacy sites). An active subscription does not mean its invoice has been paid. This flow does not collect a payment method. It returns the provider's collection method and state.

## Run the sandbox

The SDK is supplied by the installed `maxio-advanced-billing` plugin. The project reference defaults to this workspace's plugin location; elsewhere set the MSBuild property `MaxioSdkProject` to that plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. The SDK is not copied into the repository.

With the sandbox environment variables already set, run once from the repository root:

```powershell
dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

`Maxio:BaseUrl` is an optional complete API base address, supplied through configuration or user-secrets; when set it takes precedence over the subdomain. The SDK has no sandbox environment selector: use sandbox site credentials and a sandbox subdomain or override. The supplied `MAXIO_ENVIRONMENT` does not select an SDK server. Never put credentials in the repository.

Start the API in one terminal, using a port in the assigned block:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
$port = [int]$env:APP_PORT_BLOCK_BASE + 3
dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:$port"
```

In another terminal, authenticate and exercise the flow:

```powershell
$port = [int]$env:APP_PORT_BLOCK_BASE + 3
$base = "https://localhost:$port"
$auth = Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($auth.token)" }
Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
```

Repeating the POST returns the existing subscription. Concurrent requests may receive HTTP 409 while the first request is still being reconciled. A request for a handle outside the configured family is rejected. In-memory identity and claims disappear on restart; use a persistent database to retain identity and concurrency protection across restarts and instances.

## Deployment

The `BillingClaims` migration must be applied to the catalog database. The API checks this store at startup. Claims are acquired before customer or subscription writes; unresolved writes remain claimed and future requests look them up by their stable provider reference instead of sending another create. If the provider never confirms an ambiguous write, an operator must investigate the provider and the claim before any manual resolution. Provider records, rather than the claim table, are the source of subscription state.

Configure a private `Authentication:JwtSigningKey` of at least 32 bytes for both Web and PublicApi outside Development, and use the same key in both hosts. Existing tokens signed with the old reference-app key will no longer authenticate after changing the key. Demo users are seeded only in Development; remove any previously seeded demo accounts from existing production databases. The Development fallback key and demo password are public and must never be used in production. Secret rotation for the Maxio SDK requires a process restart.

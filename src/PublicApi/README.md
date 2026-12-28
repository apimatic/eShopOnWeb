# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The API lists products in the configured Maxio product family and creates subscriptions in Maxio. It uses remittance collection: an active subscription is not proof that its invoices have been paid. This flow does not collect a payment method. The Maxio site must support remittance billing. The response includes the provider's collection method, price in cents, currency, state and next billing date.

The SDK is supplied by the installed `maxio-advanced-billing` plugin and is referenced in place; it is not copied into this repository or published as a NuGet package. The default project reference matches this workspace. On another machine install the same plugin and pass `-p:MaxioSdkRoot=<path-to-plugin>/sdk/dotnet` to build, test and run commands.

### Configuration

PublicApi binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`. The first three are required. When provided, BaseUrl overrides the SDK's site URL. Use the sandbox site's key and subdomain for development; the SDK does not have a separate sandbox environment selector. Do not commit credentials. Development user secrets can be loaded from the supplied environment variables in PowerShell:

```powershell
dotnet user-secrets set --project src/PublicApi 'Maxio:ApiKey' $env:MAXIO_API_KEY
dotnet user-secrets set --project src/PublicApi 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN
dotnet user-secrets set --project src/PublicApi 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY
```

Both PublicApi and Web must share a private `Authentication:JwtSigningKey` of at least 32 UTF-8 bytes. The API refuses to start without one and rejects the reference app's published example key. For development, generate one outside the repository and save it to both user-secrets stores:

```powershell
$bytes = New-Object byte[] 48
[System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
$jwtKey = [Convert]::ToBase64String($bytes)
dotnet user-secrets set --project src/PublicApi 'Authentication:JwtSigningKey' $jwtKey
dotnet user-secrets set --project src/Web 'Authentication:JwtSigningKey' $jwtKey
```

Configure both hosts through a secret provider in production and restart them after rotating keys. Tokens issued before the change in signing key will no longer validate. Both hosts seed the reference users only in Development; production requires properly provisioned Identity accounts. Remove any reference accounts previously seeded into a production Identity database.

### Try it locally

From the repository root, with secrets set and the sandbox selected:

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell session, obtain a bearer token from PublicApi and use it for the subscription endpoints:

```powershell
$api = 'https://localhost:58343'
$login = Invoke-RestMethod -Method Post "$api/api/authenticate" -ContentType 'application/json' -Body (@{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
$auth = @{ Authorization = "Bearer $($login.token)" }
Invoke-RestMethod "$api/api/subscription-plans" -Headers $auth
Invoke-RestMethod -Method Post "$api/api/subscriptions" -Headers $auth -ContentType 'application/json' -Body (@{ planHandle = 'eshop-pro' } | ConvertTo-Json)
Invoke-RestMethod "$api/api/my-subscriptions" -Headers $auth
```

Use a handle returned by the plans endpoint for a different catalog. Repeating a successful request for the same user and plan returns the existing subscription. A simultaneous request may return 409 while the first is in progress; retry it. A 409 can also mean an earlier write has an unknown outcome: the application will look for its reference at Maxio but will not automatically send that write again if it cannot establish the outcome. An operator must reconcile persistent pending claims against Maxio before resolving them. A `truncated` flag indicates a list exceeded the 2,000-item cap; subscription creation is refused when the plan list is truncated.

The catalog database stores pre-write claims with primary keys for duplicate prevention across app instances. Apply the included EF migration when deploying against SQL Server. The in-memory database is only for local development: data and Identity IDs change on restart, so it cannot provide durable deduplication across restarts or multiple instances. Maxio remains the source of truth for subscription reads.


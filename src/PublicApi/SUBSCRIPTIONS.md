# Subscription billing

PublicApi offers authenticated Maxio-backed plans and subscriptions alongside the existing
basket and order flow. The caller is resolved from the PublicApi bearer token. A shopper
can subscribe once to each plan; repeating a request returns the existing subscription.
Subscriptions use Maxio's **remittance** collection method, so the site must support
remittance billing. No payment method is collected here.

## Configuration

The generated Maxio SDK is provided by the installed `maxio-advanced-billing` plugin and
is referenced in place, not copied into this repository. If the plugin is installed
elsewhere, pass `-p:MaxioSdkProject=<absolute path to MaxioAdvancedBilling.csproj>` to
`dotnet build`, `dotnet test`, and `dotnet run`.

PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` and
optional `Maxio:BaseUrl` from .NET configuration. The supplied `MAXIO_API_KEY`,
`MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` variables are mapped to
the first three keys. `Maxio:BaseUrl`, when supplied, overrides the SDK's site-derived
base address. The API key and family must be configured; the subdomain is required
unless a base URL is supplied. Use sandbox credentials and site for development.

For local Development, save the supplied values outside the repository:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$jwtBytes = [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(48)
dotnet user-secrets set 'Jwt:SigningKey' ([Convert]::ToBase64String($jwtBytes)) --project src/PublicApi
```

`Jwt:SigningKey` must contain at least 32 UTF-8 bytes and is required outside
Development. Use a unique secret managed by the deployment. If the Web host issues JWTs
for the same PublicApi, configure the same key there. Demo users are seeded only in
Development. Existing deployments must remove or disable any previously seeded demo
accounts before production use.

## Verify locally

1. Start PublicApi from the repository root:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another PowerShell session, authenticate and list plans:

   ```powershell
   $api = 'https://localhost:57863'
   $login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' -Body (@{
       username = 'demouser@microsoft.com'; password = 'Pass@word1'
   } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
   ```

3. Enroll in a returned plan and inspect the account:

   ```powershell
   Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
   ```

   Repeat the POST to see the same subscription. A concurrent request or uncertain
   provider response may return HTTP 202 while reconciliation runs; check the account
   again. Both list responses expose `truncated` when a 2,000-item cap is reached.

Use a trusted ASP.NET Core development certificate (`dotnet dev-certs https --check --trust`).
Run the SDK transport and concurrency tests with
`dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~BillingRecoveryTests`.

## Operations

Claims are stored in the Identity database before provider writes. The SQL Server
identity migration creates the claims table. In-memory mode loses users and claims on
restart; it is for local testing only, and cannot prevent duplicates across restarts.
The recovery worker looks up unresolved writes by their provider reference without
resending them. If Maxio cannot establish an outcome, the claim stays pending: an
operator must reconcile it with Maxio before any manual intervention. Do not delete a
pending claim merely to retry a charge. The singleton SDK client reads its settings
once; restart the host after credential rotation.

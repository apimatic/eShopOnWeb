# Subscription billing

PublicApi provides JWT-authenticated `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"productHandle":"..."}`), and `GET /api/my-subscriptions`. Plans come from the configured product family. Subscribe uses remittance collection: Maxio creates an invoice rather than charging a card. The response includes the provider's price in cents, currency, state and next billing date. A repeated request for the same user and product returns the same subscription, including after a successful retry lookup. A request in progress or an unresolved write returns 409.

## Configuration

Set `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` using configuration providers. `Maxio:BaseUrl` is an optional absolute URL override. In development, use user-secrets; never commit secret values. The SDK is referenced from the installed plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`, not copied into this repository. Repoint the project reference when the plugin is installed elsewhere, including CI. Restart the host after changing credentials. Select a sandbox site for development. The SDK's US server is used; this integration requires a site that supports remittance subscriptions. Remittance invoices must be settled through the billing process.

For production set `Jwt:SigningKey` to a unique secret of at least 32 UTF-8 bytes and configure real SQL Server Catalog and Identity connection strings. PublicApi does not seed demo identity users outside development. Provision production identities through your normal identity process. Restrict secret access and use HTTPS. The application's built-in development key and seeded accounts are only suitable for local testing.

Claims are stored in the Catalog database before either provider create call; apply the Catalog migrations when deploying. A claim is retained if a write might have succeeded or the process stopped during it. Reference lookup reconciles it on a subsequent request; if Maxio still reports no matching record the API returns 409 and never silently sends another create. Investigate unresolved claims against Maxio before an operator removes a claim or reattempts a write. In-memory development databases lose claims and users on restart and must not be used for production or multi-instance deployments. Request cancellation and provider errors can leave claims unresolved; this conservative behavior avoids double billing.

## Local verification (PowerShell)

```powershell
# Run once per machine; values stay in the user-secret store outside the repository.
dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell window:

```powershell
$base = 'https://localhost:54803'
$auth = Invoke-RestMethod -Method Post "$base/api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($auth.token)" }
Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
Invoke-RestMethod -Method Post "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
# Repeat the POST and confirm the same subscription ID. An immediate concurrent request may return 409 while the first completes.
```

Pick a handle returned by the first call when using another catalog. An unauthenticated request returns 401. The seed user is recreated on restart in in-memory mode; its ID and billing reference then change.

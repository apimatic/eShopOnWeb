# Subscription billing

This is a PublicApi feature, independent of basket checkout. The shopper signs in through `POST /api/authenticate` and sends `Authorization: Bearer <token>` on every billing route. A Web cookie is not sufficient.

## Configuration

Build with the .NET 10 SDK (the host targets .NET 8). Install the `maxio-advanced-billing` plugin on developer and CI machines. Its generated C# SDK is a project reference, not a package. If it isn't in the default sibling marketplace directory, set the `MaxioSdkRoot` environment variable to the absolute path of the plugin's `sdk/dotnet` directory before building.

PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` from configuration. For a fresh development setup, import sandbox settings in PowerShell from the repository root:

```powershell
@{ Maxio = @{
    ApiKey = $env:MAXIO_API_KEY
    Subdomain = $env:MAXIO_SITE_SUBDOMAIN
    ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The original environment names also work as fallbacks. `Maxio:BaseUrl` (`Maxio__BaseUrl` in the environment) overrides the US site address, including any path prefix. Only supply a trusted destination; it receives the API key. Use sandbox credentials for development. The region alone does not identify a test site. Restart after rotation. Use a protected configuration provider in production.

## Local verification (PowerShell)

1. Run `dotnet build eShopOnWeb.sln`. Set `$env:UseOnlyInMemoryDatabase='true'` and `$env:DOTNET_ROLL_FORWARD='Major'`. Run `dotnet run --no-build --project src/PublicApi --launch-profile PublicApi`.
2. In a second terminal, run:

```powershell
$api = 'https://localhost:56383/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$auth = @{ Authorization = "Bearer $($login.token)" }
$catalog = Invoke-RestMethod "$api/subscription-plans" -Headers $auth
$catalog.plans | Format-Table
```

3. Choose a returned handle. The following call creates a real recurring subscription on the configured sandbox, using remittance billing (no card). Repeat it to verify the same ID is returned, then check the account:

```powershell
$body = @{ productHandle = (Read-Host 'Plan handle') } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Headers $auth -Method Post -ContentType application/json -Body $body | Select-Object -ExpandProperty subscription
(Invoke-RestMethod "$api/my-subscriptions" -Headers $auth).subscriptions
```

## Behavior and recovery

- Only eligible, card-free plans from the configured family are offered. An incomplete catalog (`isPartial`) cannot authorize enrollment. Prices are integer cents. The account reads current Maxio values, including the subscribed price, state, next assessment (`nextBillingDate`) and regular period end (`currentPeriodEndsAt`). A missing date is null. `isPartial` on an account means some records could not be safely projected.
- Only `productHandle` is needed. The server resolves the Identity account and email. Because the sample has no personal names, the customer uses the label “eShop Shopper”. Each user can enroll once per handle; a second plan is independent. Termination and re-enrollment are not part of this feature.
- `201` confirms creation; `200` confirms an existing or recovered subscription. `202` means **not confirmed**: check the account's `pending` flag. A worker rechecks outstanding writes by reference, never replays them. If only customer creation was recovered, submit the same plan again once pending clears. Persistent misses require investigation against Maxio before releasing a claim; never delete a reservation on age alone.
- Use the existing SQL Server stores and the `AddBillingClaims` catalog migration for durable operation. The in-memory demo loses both claims and user IDs on restart. Restarting the demo can therefore create a new sandbox customer. Keep the host running throughout verification.
- For offline regression tests, unset `ASPNETCORE_URLS` in the test shell to prevent inherited HTTPS redirects and run `dotnet test eShopOnWeb.sln`. The subscription tests stub the generated SDK's HTTP transport.

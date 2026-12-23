# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the Maxio Advanced Billing plugin's generated .NET project. Install the plugin on each build machine, including CI. The project reference defaults to the plugin under `CODEX_HOME`. If your installation differs, set the `MaxioSdkProject` environment variable to the absolute path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. Building the SDK requires .NET 10.

### Local sandbox

The Development profile reads .NET user-secrets. To provision them for a new checkout, run the following PowerShell from the repository root with the sandbox variables set. Restart the process after changing credentials.

```powershell
$env:DOTNET_ROLL_FORWARD = "Major"
@{
    "Maxio:ApiKey" = $env:MAXIO_API_KEY
    "Maxio:Subdomain" = $env:MAXIO_SITE_SUBDOMAIN
    "Maxio:ProductFamilyHandle" = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
    "MAXIO_ENVIRONMENT" = $env:MAXIO_ENVIRONMENT
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = "true"
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The three section keys above take precedence over the corresponding raw environment variables. The region selects the SDK's hosting environment. An optional `Maxio:BaseUrl` overrides the server address, including its path, and makes the subdomain optional. Only use a trusted billing endpoint. Changing the configured site or switching to an override also changes the scope of billing references.

### Verify in a second PowerShell window

```powershell
$api = "https://localhost:55203/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
    @{ username = "demouser@microsoft.com"; password = "Pass@word1" } | ConvertTo-Json
)
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$body = @{ productHandle = "eshop-pro" } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

Select any returned handle when testing another catalog. Repeat the POST and compare the subscription IDs. The first confirmed enrollment returns 201. An existing enrollment returns 200. A concurrent or unconfirmed write can return 202 with a retry interval. The account reads current provider data, including the price in cents, billing interval, state, currency, and next assessment time. A missing date appears as null.

### Operational behavior

- Enrollment is limited to one subscription per account and product handle, including historical subscriptions. Changing, canceling and reactivating subscriptions are outside these routes.
- Only plans in the configured family that are unarchived, have handles and do not require cards are offered. The request must name a plan explicitly. Maxio handles recurring invoicing through remittance. This flow sends no card details, disables invoice emails for new subscriptions and does not collect payment. The sample Identity record has no given or family name, so new customers use generic names and the verified account lookup supplies their email.
- The Identity database stores write reservations. Use SQL Server and apply the Identity migration for durable coordination across instances. The in-memory provider supports only one process and loses reservations at restart. Seeded demo identities keep stable references so successful enrollments remain discoverable in Maxio.
- A lost response triggers a lookup by reference. The background worker rechecks unresolved writes without repeating them. A persistent pending result needs operator review against Maxio before any reservation is removed.
- The sample app ships with demo users and a sample JWT signing key. Replace those defaults before a production rollout.

Run the automated suite from the repository root with `DOTNET_ROLL_FORWARD=Major` on this machine. Clear inherited `ASPNETCORE_URLS` in the test shell before running `dotnet test eShopOnWeb.sln` so host URLs do not cause redirects in the storefront tests. The subscription tests replace the SDK's HTTP transport and do not contact Maxio.

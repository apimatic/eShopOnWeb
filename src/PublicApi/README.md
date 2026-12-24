# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

This API uses the .NET SDK bundled with the `maxio-advanced-billing` plugin. Build with the .NET 10 SDK and run with the ASP.NET Core 8 runtime. PublicApi references the SDK project in the sibling marketplace installation; if installed elsewhere, set the `MaxioSdkProject` environment variable to the absolute path of `<plugin>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before restore/build. CI needs the plugin too.

The three required development settings are stored outside the checkout. To provision a new machine from the sandbox variables, run in PowerShell at the solution root:

```powershell
@{ Maxio = @{
    ApiKey = $env:MAXIO_API_KEY
    Subdomain = $env:MAXIO_SITE_SUBDOMAIN
    ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

For deployment use the same `Maxio:` keys from a secret store. Optional `Maxio:BaseUrl` replaces the site-derived address (HTTPS or loopback HTTP, no user info/query/fragment). Only point it at a trusted billing host: it receives the API credential. Restart on rotation. The sandbox is selected by site and key, not by a separate SDK sandbox switch.

### Verify locally (PowerShell)

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another terminal, use the HTTPS URL printed by PublicApi:

```powershell
$api = 'https://localhost:55963/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
(Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
(Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body).subscription | ConvertTo-Json
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json
```

Pick an exact `productHandle` from the catalog. Prices are integer cents. The POST returns 200 with the provider's subscription for both a new enrollment and a replay. Repeat the POST: the ID should match, and the account should show one row. The API uses the signed-in Identity ID and email, not caller-provided customer fields. The sample lacks profile names, so billing uses the display name “eShop Shopper”. The cardless flow creates **remittance invoices**, not a card charge; an active subscription is not proof of payment. No basket or order is created.

The catalog database holds write reservations, not cached billing state. Run the `AddBillingClaims` migration with the existing SQL Server setup for durable, shared duplicate prevention. In-memory databases reset on restart, including the seeded users' IDs; the remote sandbox does not reset. Use one process for the demo. The service reserves one customer per user and one subscription per user/handle, not a new enrollment on cancellation. It reads Maxio on every account view. A 503 or timeout may mean the result is not yet known: check the account. Pending writes are reconciled by reference without automatic resubmission. An explicit provider refusal releases the reservation; unresolved ones require a fresh not-found after 24 hours before a new shopper attempt is allowed.

The API integration tests stub the SDK transport. Run `dotnet test eShopOnWeb.sln` with `ASPNETCORE_URLS` unset so HTTPS redirection does not interfere with the test hosts.


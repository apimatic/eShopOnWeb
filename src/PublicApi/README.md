# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The subscription endpoints use Maxio Advanced Billing independently of the basket and order flow. All three require a PublicApi bearer token. Prices are integer cents in the site's primary currency; the subscription response uses the subscription's price and current period end from Maxio. Signup uses invoice collection (`remittance` on relationship-invoicing sites, `invoice` on legacy sites): no card is collected and payments are not automatically collected. Plan responses disclose this and whether a payment method is required. Some plans may still reject signup without a payment profile.

Set `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` through configuration or the environment variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY`. `Maxio:BaseUrl` is optional; if supplied, it is the HTTPS API base including any path prefix (HTTP is allowed only on loopback for local testing). The default is derived from the configured subdomain. Never commit credentials. For local development, load the environment into the PublicApi user-secrets store:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' "$env:MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

For this machine, start PublicApi from the repository root:

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

Then in another PowerShell window (use the HTTPS URL from the launch profile):

```powershell
$api = 'https://localhost:21783'
$login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' -Body (@{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
```

Choose a handle returned by the plan endpoint; `basic-plan` is another seeded sandbox option. Repeating the same signup for the same account, site and plan returns the existing subscription. Authentication failures return 401; unavailable handles return 400. A 409 indicates an unresolved signup: do not submit another enrollment outside the app. Investigate the saved enrollment reference in Maxio and reconcile it before any manual recovery. A 503 indicates the billing service could not be reached or is rate-limiting requests; wait before trying again. A 422 indicates Maxio rejected the enrollment.

The Identity database stores the enrollment reservation with a unique site/user/plan key before the Maxio signup; its migration is applied with the other Identity migrations. A timeout or ambiguous response is never blindly replayed, even after Maxio's 60-minute duplicate-token window. A recovered subscription is read from Maxio. In-memory mode loses users and reservations on restart and is only for local testing; use a persistent SQL Server database for real billing, and back it up. The Maxio site itself retains test customers and subscriptions after the app stops.

The sample's development JWT key and seeded passwords are public. Outside development, set a private `Jwt:Key` (at least 32 UTF-8 bytes) in both Web and PublicApi configuration, and replace or disable the sample accounts and passwords. Tokens issued before the user-ID claim was added cannot access subscription account endpoints; sign in again. The sample's other production security settings should also be reviewed before deployment.


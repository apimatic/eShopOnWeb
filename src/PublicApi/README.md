# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

PublicApi exposes JWT-authenticated endpoints backed by the configured Maxio Advanced Billing product family:

- `GET /api/subscription-plans` lists the available plans and indicates whether the provider's catalog was truncated.
- `POST /api/subscriptions` enrolls the authenticated eShop user in a plan. Send `planHandle` and, optionally, `firstName` and `lastName`; customer identity is taken from the bearer token.
- `GET /api/my-subscriptions` lists the authenticated user's subscriptions.

Enrollment does not collect a card. It uses Maxio invoice collection on legacy Statements sites and falls back to remittance collection when a Relationship Invoicing site rejects invoice mode.

Configure these keys in the `Maxio` configuration section: `ApiKey`, `Subdomain`, and `ProductFamilyHandle` are required; `BaseUrl` is optional and, when set, overrides the SDK server address verbatim. For local development, copy the sandbox environment values into the PublicApi user-secrets store without putting them in this repository:

```powershell
$project = "src/PublicApi/PublicApi.csproj"
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project $project
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project $project
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project $project
```

Set `Maxio:BaseUrl` with user-secrets only when the deployment needs a custom API base address. The SDK uses its US server configuration; supply the sandbox site's subdomain and API key for sandbox use. Restart PublicApi after changing credentials.

For local API verification, trust/check the HTTPS dev certificate with `dotnet dev-certs https --check --trust`. In the PublicApi window, set `$env:DOTNET_ROLL_FORWARD = "Major"` if the ASP.NET Core 8 runtime is unavailable, set `$env:UseOnlyInMemoryDatabase = "true"`, then run `dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi`. In another PowerShell window, authenticate using the seeded eShopOnWeb demo account and its existing development password, then send the returned token as a bearer token:

```powershell
$base = "https://localhost:18563"
$login = Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType "application/json" -Body (@{
  username = "demouser@microsoft.com"
  password = "<the development DEFAULT_PASSWORD from AuthorizationConstants>"
} | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
$plans.plans | Format-Table handle, name, price, billingIntervalUnit
```

Choose a returned plan handle and enroll once. Repeating the same request returns the existing subscription rather than creating another one:

```powershell
$subscription = Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $headers -ContentType "application/json" -Body (@{
  planHandle = "<handle from the plan list>"
} | ConvertTo-Json)
$subscription | Format-List planName, price, currency, state, nextBillingAt
Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
```

The in-memory provider loses both identity claims and seeded users when PublicApi stops. Repeating a request is idempotent within one running process; restart-persistent claims require a durable Identity database and applying the included migration.

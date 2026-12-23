# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the Maxio Advanced Billing plugin's bundled .NET SDK. The build needs a .NET 10 SDK and the plugin on each workstation and CI agent. The project defaults to the plugin under `CODEX_HOME`. For another installation, set the `MaxioSdkRoot` environment variable to the plugin's `sdk/dotnet` directory. The app targets .NET 8.

Configure the following keys through user-secrets in Development or a protected configuration provider in deployment. Restart PublicApi after rotating credentials.

| Key | Source | Purpose |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | API authentication |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site on the SDK's default US host |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Catalog exposed to shoppers |
| `Maxio:BaseUrl` | Optional `Maxio__BaseUrl` | Full base address, including any path prefix, overriding the subdomain. Use HTTPS or loopback HTTP. |

Section values take precedence over the single-underscore environment variables. The sandbox is selected by its credentials and site. To import them from PowerShell in the repository root, pipe JSON directly into the secret store.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

### Try the sandbox

1. Start PublicApi from the repo root with its assigned launch profile.

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

2. In another PowerShell window, authenticate the seeded demo shopper and browse offers.

```powershell
$api = 'https://localhost:55123/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans
```

3. Choose a returned handle. This creates a real sandbox subscription on first use. Remittance leaves the invoice payable without capturing a card. Repeating the same request returns the existing subscription.

```powershell
$handle = Read-Host 'Plan handle'
$body = @{ planHandle = $handle } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

Compare the subscription ID, plan, price in cents, state and next billing date. A missing next assessment appears as null. The API returns 400 for invalid input, 409 while confirmation is pending and 422 for provider validation failures. A 409 can be followed by a fresh account read. Responses omit provider error bodies.

### Operations

Maxio holds the subscription details. The Identity database stores write claims and provider IDs. Use a shared SQL database for multi-instance deployments. The existing Identity migration process creates the claims table. In-memory claims disappear on restart. Stable demo user IDs let a new process rediscover sandbox subscriptions. A lost write response triggers a provider lookup. An unresolved claim blocks another write for ten minutes, after which a new request must check Maxio again before taking ownership.

The reference app uses a demo JWT signing key and seeded passwords. Replace these before exposing any endpoints publicly. The billing integration tests use an isolated Identity database and an in-process HTTP handler. Run `dotnet test eShopOnWeb.sln` with `ASPNETCORE_URLS` unset so the existing HTTP test clients avoid HTTPS redirects.


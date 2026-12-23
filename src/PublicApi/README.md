# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

The PublicApi exposes a separate JWT-protected subscription capability. It uses Maxio Advanced Billing as the billing system of record and leaves the existing Basket and Order checkout unchanged.

Configure these keys in the `Maxio` section. Development secrets belong in .NET user-secrets; production deployments should supply the same keys through their secret configuration provider. Never put API credentials in an `appsettings` file.

| Configuration key | Value source |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional absolute HTTPS API base URL. When present, PublicApi uses it verbatim; otherwise the SDK derives its address from `Maxio:Subdomain`. |

For a local PowerShell session, copy the environment values into the PublicApi user-secrets store:

```powershell
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ApiKey" $env:MAXIO_API_KEY
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY
```

Set `Maxio:BaseUrl` only when an override is needed. Development should use the sandbox API key and sandbox site subdomain. The SDK's configured US server group is used with those sandbox credentials. The Maxio client is created once for the process, so restart PublicApi after changing secrets.

### Routes

All three routes require a bearer token from `POST /api/authenticate`; the caller's eShop user ID comes from the token and is never accepted in a request body.

| Method and route | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Lists active recurring plans in the configured product family, including handle, price, interval, and default recommendation. |
| `POST /api/subscriptions` | Creates or returns the caller's subscription. The JSON body accepts an optional `planHandle`; omit it to choose the recommended default. |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions with plan, subscribed price, state, and next billing date. |

The initial `POST /api/subscriptions` response uses `201 Created`. Repeating the same request returns the existing subscription, so a double-click does not create a second enrollment. A response with `409 Conflict` means a prior write has an unresolved provider outcome; retry after the reference lookup can reconcile it.

No-card signups use Maxio's `invoice` collection method. The API sends no card or payment-profile data and does not start a 3DS flow.

Persistent Identity databases need the `AddMaxioBillingMappings` EF migration applied by the deployment's normal migration process. The in-memory provider used for local verification ignores migrations and loses seeded users and mappings when the app stops, so run authenticate, browse, subscribe, repeat, and account lookup within one process.

### Verify locally against the sandbox

The development seed user can authenticate with `demouser@microsoft.com` and the development password configured by `AuthorizationConstants.DEFAULT_PASSWORD`. Run these commands from the repository root in PowerShell after setting user-secrets above:

```powershell
dotnet dev-certs https --trust
$env:DOTNET_ROLL_FORWARD = "Major"
$env:UseOnlyInMemoryDatabase = "true"
dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
```

In a second PowerShell window, authenticate and run the subscription flow. PublicApi uses the ports in its `PublicApi` launch profile.

```powershell
$login = Get-Credential -UserName "demouser@microsoft.com" -Message "Enter the eShop development password"
$auth = Invoke-RestMethod -Method Post -Uri "https://localhost:54643/api/authenticate" -ContentType "application/json" -Body (@{ username = $login.UserName; password = $login.GetNetworkCredential().Password } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($auth.token)" }
$plans = Invoke-RestMethod -Method Get -Uri "https://localhost:54643/api/subscription-plans" -Headers $headers
$plans.plans
$first = Invoke-RestMethod -Method Post -Uri "https://localhost:54643/api/subscriptions" -Headers $headers -ContentType "application/json" -Body (@{ planHandle = $null } | ConvertTo-Json)
$again = Invoke-RestMethod -Method Post -Uri "https://localhost:54643/api/subscriptions" -Headers $headers -ContentType "application/json" -Body (@{ planHandle = $first.subscription.planHandle } | ConvertTo-Json)
$mine = Invoke-RestMethod -Method Get -Uri "https://localhost:54643/api/my-subscriptions" -Headers $headers
$first.subscription
$again.subscription
$mine
```

The first subscription should report the plan, subscribed price, state, and next billing date. The repeat request should return the same subscription ID, and `/api/my-subscriptions` should contain one matching subscription. With the seeded demo catalog, the recommended plan is `eshop-pro`; plan handles are used at runtime so Maxio's numeric IDs can change.


# Subscription billing

The PublicApi uses Maxio as the source of plan and subscription state. It uses the site's currency and invoicing mode; no card is collected. Subscriptions are billed by remittance on relationship-invoicing sites and by invoice on legacy sites. Confirm that the chosen product can be purchased without a payment profile.

The SDK is supplied as source by the installed Maxio plugin and requires the .NET 10 SDK. The project defaults to the plugin location used by this workspace. On another machine set the MSBuild property or environment variable `MaxioSdkProject` to that plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`; the plugin must be available to the build and CI.

## Local sandbox verification (PowerShell)

From the repository root, populate PublicApi user-secrets from the supplied sandbox environment:

```powershell
dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
dotnet dev-certs https --check --trust
dotnet build src/PublicApi
```

The app also maps those three environment variables to the corresponding `Maxio:` keys. The optional `Maxio:BaseUrl` overrides the SDK base address verbatim; it can be supplied through user-secrets or `Maxio__BaseUrl`. Point the credentials and site at a sandbox for testing. The SDK does not offer a separate sandbox environment switch.

Start PublicApi in one terminal, within the assigned port block:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
$port = [int]$env:APP_PORT_BLOCK_BASE
$securePort = $port + 1
dotnet run --no-launch-profile --project src/PublicApi --urls "http://localhost:$port;https://localhost:$securePort"
```

In a second terminal:

```powershell
$base = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 1)"
$login = Invoke-RestMethod -Method Post "$base/api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
$plans
$plan = $plans.plans | Where-Object handle -eq 'eshop-pro' | Select-Object -First 1
$body = @{ planHandle = $plan.handle } | ConvertTo-Json
Invoke-RestMethod -Method Post "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $body
Invoke-RestMethod -Method Post "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $body
Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
```

The two POSTs should return the same subscription ID. For another catalog, select a handle from `$plans.plans`. A 202 response means the provider outcome is being reconciled; repeat the request or check the account later. A transient provider state can briefly be `pending` with no billing date. Stop the host with Ctrl+C.

## Deployment

Use a persistent identity database shared by all PublicApi instances. The identity migration adds the primary-key billing claims and is applied during normal identity seeding. A claim is inserted before each provider write; failed or uncertain writes are reconciled using the stored provider reference and are never automatically resent while unresolved. A claim whose outcome cannot be found remains pending and requires investigation. The in-memory database is only for development: restarting it loses the identity and claims, so it cannot protect against duplicates across restarts.

Set the same strong, secret `Authentication:JwtSigningKey` (at least 32 UTF-8 bytes) in Web and PublicApi outside development. Both hosts reject missing or short keys outside development; development alone uses the reference app's sample signing key. Configure the Maxio keys in a secret store and restart the host after rotating them. The integration disables SDK write retries and request-body logging. The existing basket and checkout flow remains separate.

Plan results include `truncated`; a truncated list cannot be used for subscription creation. A maximum of 100 pages is read. `GET /api/my-subscriptions` uses Maxio's customer-subscription operation, which exposes no pagination controls in the SDK.

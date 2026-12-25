# Subscriptions in PublicApi

The JWT-protected subscription endpoints use Maxio as the source of billing state. `GET /api/subscription-plans` lists non-archived plans in the configured family that do not require a card; `POST /api/subscriptions` accepts `{ "planHandle": "..." }`; `GET /api/my-subscriptions` lists the caller's subscriptions. Amounts are integer minor units in the returned currency. Lists include `truncated`; enrollment is refused if the offered-plan list is truncated. A repeated subscription to the same plan returns the existing subscription. A `409` means the result is being reconciled; it does not mean a second enrollment was sent.

The app uses the site's invoicing architecture to select remittance or invoice collection. No card is collected, and invoice emails are disabled. A subscription can therefore create an amount due even when no card is required. The current integration supports one subscription per user and plan; canceled subscriptions are not automatically recreated.

## Local sandbox setup

The generated SDK is supplied by the installed Maxio plugin and is not copied into this repository. The project reference defaults to the plugin path in this workspace. On another machine set the MSBuild property `MaxioSdkProject` (or the environment variable of the same name) to the installed plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. CI needs the same plugin and property.

From the repository root in PowerShell, with the sandbox environment variables already supplied:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
# For a fresh setup, give both hosts the same private JWT signing key:
$taskJwtKey = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
dotnet user-secrets set 'Jwt:SigningKey' $taskJwtKey --project src/PublicApi
dotnet user-secrets set 'Jwt:SigningKey' $taskJwtKey --project src/Web
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The `Maxio:` section binds `ApiKey`, `Subdomain`, `ProductFamilyHandle`, and optional `BaseUrl`; the three `MAXIO_` variables above are also accepted as fallbacks. A configured `BaseUrl` replaces the SDK's derived API base address verbatim. User-secrets are for local development; use a secret provider for deployment and restart the service after rotating a secret. The same `Jwt:SigningKey` must be configured on both hosts. Outside Development, PublicApi rejects a missing, short, or published reference-app JWT key and does not seed demo users. Provision real Identity users and use a durable SQL database for production.

In a second PowerShell window, replace the base URL if your assigned PublicApi port differs:

```powershell
$base = 'https://localhost:57563'
$login = Invoke-RestMethod -Method Post "$base/api/authenticate" -ContentType 'application/json' -Body (@{ username='demouser@microsoft.com'; password='Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
Invoke-RestMethod -Method Post "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body '{"planHandle":"eshop-pro"}'
Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
```

Repeat the POST to verify it returns the same subscription. The local HTTPS certificate must be trusted (`dotnet dev-certs https --check --trust`). The in-memory database resets on restart, including Identity user IDs and billing claims; Maxio data does not reset. Do not use it for production or expect it to recover mappings across runs. The SQL migration creates durable claims. An unresolved claim is retained and periodically checked by reference; if a write never reached Maxio, an operator must investigate it before removing the claim, as a missing lookup alone does not establish that it is safe to send again.

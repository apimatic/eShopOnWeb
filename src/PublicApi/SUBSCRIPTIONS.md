# Subscription billing

PublicApi offers JWT-authenticated endpoints alongside the existing basket checkout:

- `GET /api/subscription-plans` lists the configured Maxio product family.
- `POST /api/subscriptions` accepts `{ "planHandle": "..." }`.
- `GET /api/my-subscriptions` reads the current customer's subscriptions from Maxio.

Prices are in cents. Collection is **remittance**: Maxio creates an invoice; no card is collected or charged by this flow. A repeated signup for the same account and plan returns the existing subscription. A simultaneous request can return 409 while the first is being reconciled. The `truncated` flag indicates that a paged result hit the safety limit; enrollment is refused when the offered-plan list is incomplete.

## Local sandbox setup (PowerShell)

Use sandbox credentials and an appropriate sandbox family. Store them outside this repository:

```powershell
dotnet user-secrets set --project src/PublicApi 'Maxio:ApiKey' $env:MAXIO_API_KEY
dotnet user-secrets set --project src/PublicApi 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN
dotnet user-secrets set --project src/PublicApi 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY
$jwtKey = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
dotnet user-secrets set --project src/PublicApi 'Jwt:SigningKey' $jwtKey
dotnet user-secrets set --project src/Web 'Jwt:SigningKey' $jwtKey
```

`Maxio:BaseUrl`, when configured, overrides the SDK's US site address verbatim. Configure it through user-secrets or your deployment's secret/configuration provider. The Maxio SDK supplied by the plugin is a source project outside this repository. Set the MSBuild property `MaxioSdkRoot` to the plugin's `sdk/dotnet` directory if the default relative location is different. The SDK is not published as a NuGet package; CI and other developers need that plugin source available. The SDK client captures configuration on first resolution; restart after rotating the API key.

With the assigned launch profile, start PublicApi:

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell session, obtain a token and exercise the flow. The example identity and password are development seed data only. Use a plan handle returned by your configured family:

```powershell
$api = 'https://localhost:19263'
$login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = 'Bearer ' + $login.token }
Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"planHandle":"eshop-pro"}'
Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
```

Repeat the POST to confirm the same subscription ID is returned. Adjust the port to the launch profile or your assigned block. The development HTTPS certificate must be trusted.

## Deployment and recovery

Use a persistent SQL Server identity database and apply the Identity migration before serving traffic. A primary-key claim is saved before each provider write. A provider timeout or unreadable success leaves the claim in place; retries look up the provider reference and do not issue a second write when the outcome is unknown. An unresolved claim requires operator investigation if the provider never returns the object. Do not remove a claim without confirming the provider outcome. The in-memory database is for local demonstration only: its claims disappear on restart and cannot prevent duplicate writes across a crash or multiple instances. Existing deployments must remove or secure any previously seeded demo accounts, because their default credentials are public; production startup no longer creates them. Supply a private, shared `Jwt:SigningKey` of at least 32 UTF-8 bytes to Web and PublicApi and protect it as a secret.

# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The JWT-authenticated subscription endpoints are independent of the basket and order flow. Plans come from the configured Maxio product family. Enrollments use invoice or remittance collection, selected from the site's invoicing architecture: a subscription can create an amount due without collecting a card. The subscription response includes its price, currency, state, next assessment date and collection method.

For this sandbox, from the repository root in PowerShell:

1. Set `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`, and `MAXIO_ENVIRONMENT` in the environment. Store the first three outside the repository in .NET user secrets:

   ```powershell
   dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

2. Start PublicApi on the assigned HTTPS port, in a separate terminal:

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet dev-certs https --check --trust
   dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
   ```

3. In another terminal, authenticate and exercise the flow:

   ```powershell
   $url = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
   $auth = Invoke-RestMethod "$url/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   Invoke-RestMethod "$url/api/subscription-plans" -Headers $headers
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$url/api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$url/api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$url/api/my-subscriptions" -Headers $headers
   ```

   Repeating the POST returns the same subscription; a simultaneous or uncertain request may return HTTP 202 while reconciliation is pending. Try `basic-plan` as another subscription. The returned plans depend entirely on the configured family. A truncated list cannot be used for enrollment.

`Maxio:BaseUrl` optionally overrides the SDK's derived US URL verbatim. These settings can also be supplied through standard configuration (`Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle`, `Maxio__BaseUrl`); the three `MAXIO_*` variables above take precedence when present. Development rejects writes unless the site reports itself as a test site. Credentials and server configuration are captured at startup; restart to rotate them.

The SDK is provided by the installed Maxio plugin rather than NuGet. `PublicApi.csproj` references its local project; set the MSBuild property `MaxioSdkProject` to the SDK project's path when the plugin is installed elsewhere.

In-memory Identity and catalog data, including billing claims, disappear on restart; Identity also assigns new user IDs. Use the existing SQL Server catalog and identity databases for durable deployments, and apply the included catalog migration. A claim is retained when a write's outcome is unknown, so later reads or retries look up its provider reference without resending it. If Maxio never confirms an uncertain write, it stays pending for operator investigation. One enrollment per user, site and plan is retained, including after cancellation; changing or restarting a subscription is not implemented here.

Outside Development, configure a unique `Jwt:SigningKey` of at least 32 bytes in the PublicApi secret store; the token issuer and validator must share it. Demo accounts are seeded only in Development. Remove or disable any demo accounts already present in an existing production identity database before exposing it.


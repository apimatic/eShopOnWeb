# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

These authenticated endpoints use Maxio as the source of subscription status and pricing:

* `GET /api/subscription-plans` returns plans in `Maxio:ProductFamilyHandle` and a `truncated` flag.
* `POST /api/subscriptions` accepts `{ "planHandle": "..." }`. Repeating a request for the same user and plan returns the existing subscription.
* `GET /api/my-subscriptions` returns the caller's subscriptions.

Subscriptions use Maxio's **remittance** collection method: the amount is due via invoice; this integration does not collect a payment method or payment. The reported next billing date is the end of the current recurring period. A 409 indicates an in-flight or unresolved provider write. A background worker looks up pending references; the service will not issue another write while its outcome is unknown.

### Run locally (PowerShell)

The Maxio plugin's generated .NET SDK is referenced in place. The default project-reference path targets this workspace's installed plugin; on another machine pass `-p:MaxioSdkProject=<absolute-path-to-MaxioAdvancedBilling.csproj>` to build and run, or set `MaxioSdkProject` in the environment. The plugin must be installed there; the SDK is not copied into this repository.

1. Set `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY` to your sandbox values in your environment. Copy them into the PublicApi user-secrets store, without writing values into the repository:

   ```powershell
   dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

   `Maxio:BaseUrl` is an optional literal API base URL override. `Maxio:ApiKey`, `Maxio:ProductFamilyHandle`, and either `Maxio:Subdomain` or `Maxio:BaseUrl` are required. The sandbox is selected by the configured site; there is no separate SDK sandbox environment. The client captures settings at startup; restart to rotate them.

2. Provision a strong, unique JWT signing key once in user-secrets. Existing development tokens signed by the old checked-in key are no longer accepted:

   ```powershell
   $jwtBytes = [byte[]]::new(48)
   [System.Security.Cryptography.RandomNumberGenerator]::Fill($jwtBytes)
   $jwtSecret = [Convert]::ToBase64String($jwtBytes)
   dotnet user-secrets set Jwt:SigningKey $jwtSecret --project src/PublicApi
   dotnet user-secrets set Jwt:SigningKey $jwtSecret --project src/Web
   ```

3. Start PublicApi in development, using the assigned HTTPS port:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet dev-certs https --check --trust
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

4. In another PowerShell window, obtain a token and call the endpoints (replace the port with your assigned PublicApi HTTPS port if different):

   ```powershell
   $api = 'https://localhost:17763/api'
   $login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $token = (Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body $login).token
   $headers = @{ Authorization = "Bearer $token" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"planHandle":"eshop-pro"}'
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

The seeded demo login and in-memory database are for local use only. In-memory data, including user IDs and duplicate claims, is lost on restart; the two hosts' in-memory identities are separate, so use a PublicApi token for these endpoints. Production requires a persistent SQL Server Identity database with the included migration, the same secure `Jwt:SigningKey` in Web and PublicApi, secure `Maxio:` settings from the deployment's secret/configuration provider, and a real authentication policy. Claims use database primary keys so multiple instances share the same write gate. Unresolved claims intentionally remain blocked: an operator should investigate the claim's reference in Maxio and reconcile it before removing a claim; a 404 alone does not prove a write failed. Do not change the configured site/base URL for an existing database without planning a reference migration.


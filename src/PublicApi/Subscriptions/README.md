# Subscription billing (PublicApi)

This adds Maxio subscriptions alongside the existing basket and orders. Maxio is authoritative for plan and subscription state. Each authenticated user may have one subscription per product handle; repeated requests return that subscription. Subscriptions use **remittance** collection, so an invoice is due without capturing a card; active status does not mean the invoice has been paid.

## Configuration

PublicApi binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`. The override is used as supplied; otherwise the SDK builds its regional site URL from the subdomain. Select a sandbox using sandbox site credentials. Missing required settings prevent startup. Set a private `Jwt:SigningKey` of at least 32 UTF-8 bytes in both Web and PublicApi; outside Development, PublicApi rejects the reference app's published demo key. Restart after rotating settings. The local keys have already been loaded into user-secrets on this machine.

On another development machine, configure secrets outside the repository (PowerShell):

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
# Set the same independently generated private Jwt:SigningKey in both projects' user-secrets.
```

For deployment, supply `Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle`, optional `Maxio__BaseUrl`, and `Jwt__SigningKey` through your secret/configuration provider. Configure the same JWT key in Web if it issues tokens for this PublicApi. Do not use the development fallback key in production. HTTPS is required in production.

The Maxio plugin's generated SDK is referenced in place. The default project reference assumes this workspace's sibling `codex-home` plugin installation; elsewhere provide `-p:MaxioSdkProject=<absolute-path-to-MaxioAdvancedBilling.csproj>` when building/running. The generated SDK requires a .NET 10 SDK, even though the app targets .NET 8.

## Verify locally

1. From the repository root in PowerShell, set `$env:UseOnlyInMemoryDatabase='true'` and `$env:DOTNET_ROLL_FORWARD='Major'`, then run `dotnet run --project src/PublicApi --launch-profile PublicApi`.
2. In another PowerShell window, authenticate to PublicApi, then list the family plans:

   ```powershell
   $api = 'https://localhost:19043/api'
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = 'Bearer ' + $auth.token }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   ```

3. Subscribe using a handle returned by the list, then repeat the request and list the account's subscriptions:

   ```powershell
   $body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

   The two POSTs should identify the same subscription. The response includes its plan, price in cents, currency, state, and next billing date. Try `basic-plan` as the other seeded plan. An anonymous request receives 401.

Claims are stored in the existing Identity database and its migration is applied during SQL Server startup. For an ambiguous provider write, the claim stays in place and subsequent requests reconcile the deterministic provider reference; a 409 means reconciliation is pending. If it remains pending, an operator must investigate the provider before clearing any claim. Never blindly remove a claim. The in-memory provider is for development only: it loses users and claims on restart, so it cannot guarantee duplicate prevention across restarts. Use the persistent SQL Identity database for production and multiple instances. The existing reference app's demo accounts, passwords, and other development settings also require production hardening.

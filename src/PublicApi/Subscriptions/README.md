# Subscription billing

The PublicApi exposes Maxio plans and subscriptions alongside the existing checkout. All three endpoints require a PublicApi bearer token. Enrollment uses **remittance** collection: Maxio generates the billing obligation without collecting a card; `active` does not mean an invoice has been paid. The plan must be in the configured family and must not require a card.

## Run locally (PowerShell)

1. The Maxio sandbox variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` are mapped to `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle`. This workspace's values were also stored in PublicApi user-secrets. Alternatively set those section keys through a secret store. `Maxio:BaseUrl` is optional and, when supplied, replaces the SDK's base URL verbatim. The SDK has no sandbox environment selector: use a sandbox site and sandbox credentials. The integration uses its US server group; `MAXIO_ENVIRONMENT` is not a sandbox switch.
2. From the repository root:

   ```powershell
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

   The profile listens on `https://localhost:18083` in this workspace. Trust the development certificate if needed with `dotnet dev-certs https --trust`.
3. In a second PowerShell window obtain a JWT and list plans:

   ```powershell
   $base = 'https://localhost:18083'
   $login = Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
   ```

4. Use a handle returned by that list, subscribe, and inspect the account:

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
   ```

   Repeating the POST returns the same subscription. A concurrent or unresolved request can return HTTP 409 while the service reconciles it. The response includes price in cents, currency, state, collection method and next billing date. A plan-list `truncated` flag means the list reached its safety cap and enrollment is disabled until it can be read completely.

## Deployment and recovery

- The SDK is supplied by the installed Maxio plugin and is referenced in place. The default `MaxioSdkRoot` assumes this workspace layout. On another machine/CI install the same plugin and supply `-p:MaxioSdkRoot=<plugin-root>/sdk/dotnet` to restore/build/publish. The SDK source is not vendored.
- Configure `Jwt:SigningKey` as a secret of at least 32 UTF-8 bytes in both Web and PublicApi outside Development, with the same value for both hosts. Development retains the reference app's public test key and must not be exposed. Protect the test account and replace the reference app's other development defaults for production.
- Use the persistent Identity SQL Server database and apply its migrations (including `AddBillingWriteClaims`) before serving billing traffic. The app's startup seeder normally applies Identity migrations when SQL Server is configured. Claims are stored before provider writes, so all API instances must share that database. In-memory storage is only for a single local run; it loses users, their IDs and claims on restart and cannot provide cross-restart or cross-instance deduplication.
- A provider write whose response is lost is reconciled using its stable application reference. An unresolved claim is deliberately retained, and later POSTs look it up again instead of sending another write. If it remains unresolved, an operator must check the provider and application database before clearing that claim; removing it without resolving the provider outcome can duplicate a subscription. No credentials or request bodies are logged. Restart after rotating the Maxio secret.
- The existing repository restore reports dependency vulnerability advisories; review and upgrade those dependencies before production.

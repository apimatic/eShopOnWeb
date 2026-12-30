# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The PublicApi exposes JWT-protected subscription endpoints. Maxio is the source of plan and subscription data. Enrollment uses invoice/remittance collection, so the customer receives an unpaid bill rather than providing a card. The existing basket and checkout remain separate.

The Maxio .NET SDK comes from the installed `maxio-advanced-billing` plugin. The default project reference expects the plugin under the adjacent `codex-home` directory; elsewhere pass `-p:MaxioSdkProject=<path-to-MaxioAdvancedBilling.csproj>` when building or running. The SDK is not copied into this repository.

Set `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` through configuration. `Maxio:BaseUrl` is an optional literal API base URL override. For local development, put values from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` into PublicApi user-secrets (do not add values to this repository). The integration also uses `Jwt:SigningKey`: supply the same private, randomly generated key of at least 32 bytes to both Web and PublicApi; non-development PublicApi refuses to start without it. Development falls back to the existing sample key if none is supplied. Restart the process after rotating a key.

To try the sandbox with PowerShell, from the repository root:

1. Run `$env:DOTNET_ROLL_FORWARD='Major'; $env:UseOnlyInMemoryDatabase='true'; dotnet run --project src/PublicApi --launch-profile PublicApi`. The HTTPS port is in `src/PublicApi/Properties/launchSettings.json`.
2. In another terminal authenticate with `$auth = Invoke-RestMethod -Method Post https://localhost:18263/api/authenticate -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'` and set `$headers = @{ Authorization = "Bearer $($auth.token)" }`.
3. Run `Invoke-RestMethod https://localhost:18263/api/subscription-plans -Headers $headers` and choose a returned handle.
4. Run `Invoke-RestMethod -Method Post https://localhost:18263/api/subscriptions -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'`, substituting the chosen handle if needed.
5. Run `Invoke-RestMethod https://localhost:18263/api/my-subscriptions -Headers $headers`. Repeating the same enrollment returns the existing subscription; concurrent enrollment may return 409 while the first is being reconciled.

The seeded account and the in-memory claim store are recreated on restart. Use SQL Server with the included migration for persistent, cross-instance claims. The reference application seeds accounts with public sample passwords; remove or secure those accounts before production. If a write's outcome is unknown, the claim remains in place and later requests look up the provider reference rather than sending another write. An operator must reconcile an indefinitely unresolved claim with Maxio before removing it; do not blindly delete claims. Lists include `truncated` if the page limit is reached.


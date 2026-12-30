# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The API uses the Maxio Advanced Billing SDK shipped with the installed plugin. The SDK project is referenced in place; set the MSBuild property `MaxioSdkProject` to its `MaxioAdvancedBilling.csproj` on machines where the plugin is installed elsewhere. The SDK requires .NET 10 to build. The application uses the net8 runtime (or runtime roll-forward).

For the sandbox, configure the secrets outside the repository in PowerShell:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$env:UseOnlyInMemoryDatabase='true'
$env:DOTNET_ROLL_FORWARD='Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

`Maxio:BaseUrl` optionally replaces the SDK's base URL verbatim. Standard .NET configuration providers can supply all four `Maxio:` keys. Use sandbox site credentials for development. Outside Development configure a unique `Jwt:SigningKey` of at least 32 UTF-8 bytes consistently on both hosts; the demonstration signing key and seeded accounts are for development only. Production needs persistent identity and catalog databases and the catalog migrations applied. The SDK client reads credentials once; restart the host after rotation.

Verify on `https://localhost:18403`:

1. POST `/api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}` and use the returned token as `Authorization: Bearer <token>`.
2. GET `/api/subscription-plans`; choose a returned `handle`. The response includes the site's currency. A `truncated` result means the list reached its safety limit and enrollment is disabled until the catalog is narrowed.
3. POST `/api/subscriptions` with `{"planHandle":"eshop-pro"}` (or another returned handle). The response contains the plan, recurring price in cents, currency, state, and next billing date. Enrollments use remittance: Maxio issues charges without capturing a card.
4. Repeat the POST and GET `/api/my-subscriptions`; the same plan should appear once. Use another authenticated account to check isolation.

One enrollment per account and plan is allowed. A 409 means a write is still being reconciled: retrying checks Maxio by reference without resending the write. A persistent unresolved claim requires an operator to check the provider before any manual intervention. The in-memory database loses both accounts and claims on restart, including their generated identity IDs; it is for demonstrations only. The SQL claim table and stable identities are required for duplicate protection across restarts and instances.


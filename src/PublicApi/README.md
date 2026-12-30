# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi references the SDK project supplied by the Maxio Advanced Billing plugin. Install the plugin on each developer and CI machine. The project defaults to the Codex plugin cache under `CODEX_HOME`. For another install, set the MSBuild property or environment variable `MaxioPluginRoot` to the plugin directory containing `sdk/dotnet`. The generated SDK requires the .NET 10 SDK.

### Sandbox setup

PublicApi binds the `Maxio` section. Store the sandbox values outside the repository. With the supplied environment variables, run the following from the repository root in PowerShell.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The three environment variables are fallbacks when the corresponding section keys are absent. The optional `Maxio:BaseUrl` overrides subdomain routing, including any path prefix. Use HTTPS or a loopback HTTP test server. Select the sandbox with its site and credentials. Restart after changing settings or rotating the key.

### Verify with Swagger

1. Open `/swagger` on the HTTPS address printed by PublicApi. POST to `/api/authenticate` with the seeded demo username and password from `AppIdentityDbContextSeed` and `AuthorizationConstants.DEFAULT_PASSWORD`.
2. Choose **Authorize** and enter `Bearer ` followed by the returned token. The storefront cookie alone cannot authorize billing.
3. GET `/api/subscription-plans`. Select an active, card-optional product from the configured family. Prices are integer cents per `interval` and `intervalUnit`.
4. POST `/api/subscriptions` with `{"productHandle":"<handle from step 3>"}`. This creates a real sandbox enrollment with invoice collection. It does not collect a card. A new enrollment returns 201. A replay returns 200 with the existing subscription. An overlapping request can return 409 while the first write is pending.
5. GET `/api/my-subscriptions` and compare the ID, plan, price, currency, state and next billing date. The date can be null while Maxio processes signup. Repeat step 4 and confirm the ID is unchanged.

### Operational notes

Maxio owns subscription state. Customer references use the Identity user ID. The two in-memory demo accounts have stable IDs so they can recover sandbox records after a restart. The app derives the required customer names from the account email because the sample Identity profile has no name fields.

The catalog database stores write claims and provider IDs. Use SQL Server with the included migration for durable claims shared across instances. In-memory storage is for a single demo process. A lost response triggers a provider lookup. An unresolved claim blocks further writes for five minutes, then a new request can take it over after another lookup. A matching enrollment is returned in any state, including canceled. This API does not renew, change or reactivate it.

Run the offline test suite with `dotnet test eShopOnWeb.sln` after clearing `ASPNETCORE_URLS` in the test shell to prevent redirects in the existing HTTP test clients. Billing tests substitute an HTTP handler under the real SDK.


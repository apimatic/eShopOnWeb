# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The bearer-authenticated subscription API is independent of storefront baskets and orders. Maxio owns prices, subscription state and the billing schedule. The app owns deduplication and keeps one enrollment per Identity user and plan. The current flow is invoice-based and does not capture a card or collect a payment at signup.

### Configure and verify in the sandbox

1. Install the `maxio-advanced-billing` plugin and use the .NET 10 SDK (the app targets .NET 8). This project references the generated SDK where the plugin is installed; if it is not in the adjacent `marketplace` tree, set `MaxioSdkProject` to the absolute path of its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before restore/build. CI and other build machines need the same plugin source.
2. Populate PublicApi's .NET user-secrets from the supplied **sandbox** environment. This PowerShell command sends configuration through stdin; it does not print the values or create a file in the repo:
   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```
   Leave `Maxio:BaseUrl` unset to use the configured subdomain. If supplied, it replaces the derived base address verbatim; use a trusted HTTPS endpoint (Development also accepts loopback HTTP). `MAXIO_ENVIRONMENT` describes the provisioned environment; site metadata, not a region label, is used to reject live sites in development.
3. Check `dotnet dev-certs https --check --trust`, set `UseOnlyInMemoryDatabase=true`, and run `dotnet run --project src/PublicApi --launch-profile PublicApi`. If .NET 8 is unavailable, also set `DOTNET_ROLL_FORWARD=Major`. Open `/swagger` on the HTTPS port in the PublicApi launch profile. Stop any earlier instance before starting; stay in your assigned port block.
4. In Swagger or another HTTP client, `POST /api/authenticate` with the Development demo shopper credentials from the app README. Authorize with `Bearer <token>` from its response. A Web cookie is not a PublicApi credential.
5. `GET /api/subscription-plans` should report `isComplete: true` and include Pro (`29900` USD cents per month) and Basic (`2900`). `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201` with the plan, recurring price, state and next billing timestamp. Repeat the request: expect `200` with the same ID. Repeat with `basic-plan` to exercise the alternate plan; `GET /api/my-subscriptions` should show both entries.
6. To run automated tests, unset any inherited `ASPNETCORE_URLS` before `dotnet test eShopOnWeb.sln`. Billing integration tests use a stub transport rather than the sandbox. The storefront checkout can still be exercised separately on the Web launch profile.

`202` means the enrollment was submitted but could not yet be confirmed; check `GET /api/my-subscriptions` and its `pendingPlanHandles`. A `503` that says the customer is being verified means the enrollment was **not** submitted. An in-host worker rechecks uncertain writes by their exact references; it does not send a second create. Investigate stale pending claims against Maxio before any administrative release. A development restart loses local claims and recreates the seeded Identity users, so it is not a durability test and can create new sandbox enrollments for the new identities.

### Deploying

Use the existing SQL Server catalog and identity stores, apply the additive `AddBillingWriteClaims` migration, and supply the Maxio configuration and a private `Jwt:SigningKey` of at least 32 bytes via protected deployment configuration. When Web issues JWTs for the PublicApi admin client, configure the same signing key in both hosts. The demo users are not allowed to use billing outside Development; remove demo credentials from deployed identity stores. Local billing can use a process-local JWT key in Development, so authenticate again after restarting. Restart the host after rotating the Maxio secret. If no Maxio settings are present the feature is disabled; partial configuration fails at startup.


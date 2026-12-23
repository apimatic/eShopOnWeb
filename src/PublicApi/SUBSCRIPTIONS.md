# Subscription billing

The endpoints use a bearer token from `POST /api/authenticate`. `GET /api/subscription-plans` returns the configured family's non-archived products, the site's currency and the invoice collection method. `POST /api/subscriptions` accepts `{ "planHandle": "..." }`; `GET /api/my-subscriptions` reads the current provider state for the authenticated user. Prices and balances are in cents. A plan may be subscribed to once per user; a repeat returns the existing subscription. A `202` means the outcome is pending reconciliation, not that the signup succeeded.

The card-free flow uses invoice collection: `remittance` on relationship-invoicing sites and `invoice` on legacy sites. An active subscription is not proof of payment: inspect `balanceInCents` and arrange payment outside this flow. Plans requiring a payment profile or additional signup steps are not supported. Catalog prices and subscription states come from Maxio, not the order database.

## Run against the sandbox (PowerShell)

1. Set the supplied `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` environment variables to sandbox values. From the repository root, load them into the PublicApi user-secrets store:

   ```powershell
   dotnet user-secrets set --project src/PublicApi Maxio:ApiKey $env:MAXIO_API_KEY
   dotnet user-secrets set --project src/PublicApi Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN
   dotnet user-secrets set --project src/PublicApi Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   ```

   `Maxio:BaseUrl` is optional; configure it through user-secrets or `Maxio__BaseUrl` to override the SDK base address verbatim. The SDK has no separate sandbox environment switch: use the sandbox site's credentials and address.

2. Run the API on the assigned launch-profile ports:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell window, sign in and call the API:

   ```powershell
   $base = 'https://localhost:54883/api'
   $login = Invoke-RestMethod -Method Post "$base/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$base/subscription-plans" -Headers $headers
   Invoke-RestMethod -Method Post "$base/subscriptions" -Headers $headers -ContentType 'application/json' -Body '{"planHandle":"eshop-pro"}'
   Invoke-RestMethod "$base/my-subscriptions" -Headers $headers
   ```

   Submit the same plan again to check that its subscription ID is unchanged. If a request is pending, allow the reconciliation worker to run and check the account again.

In-memory Identity data and billing claims disappear on restart; the seeded user's ID also changes, so restarting and subscribing again can create another sandbox customer and subscription. For a durable deployment use the Identity SQL Server database and apply its migrations. Claims are recorded before writes; uncertain writes are reconciled by provider reference. A claim with no matching provider record remains pending to avoid a duplicate: investigate it before manually removing it. The worker scans pending claims every 30 seconds and logs warnings for those unresolved for five minutes. Operators must verify the provider outcome before intervening.

The SDK is supplied by the installed plugin and is not published as a NuGet package. The project defaults to the plugin path in this workspace; on another machine set the MSBuild property `MaxioSdkProject` to that plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. CI must have the plugin available.

Outside Development, PublicApi requires a strong `Jwt:SigningKey` of at least 32 UTF-8 bytes from secure configuration. Configure the same key for Web if its issued tokens are used with PublicApi. Development retains the reference app's known demo key and must not be exposed as a production service. Existing reference-app package vulnerability warnings must also be addressed before production deployment.

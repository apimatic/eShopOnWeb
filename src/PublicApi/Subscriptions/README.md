# Subscription billing

The Public API exposes JWT-protected `GET /api/subscription-plans`, `POST /api/subscriptions` (JSON `{ "productHandle": "..." }`), and `GET /api/my-subscriptions`. Product handles must come from the configured family. Maxio supplies the current subscription state, price and next recurring billing date. The API creates subscriptions with **remittance** collection: invoices require payment outside this application; it does not collect a card or automatically charge one. The site must support remittance and the chosen product must permit signup without a payment profile.

## Local sandbox verification (PowerShell)

1. With the sandbox environment variables provided, load the three settings into the PublicApi user-secrets store (outside the repository):

   ```powershell
   dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

2. Run the API on its assigned launch-profile ports:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell window, obtain a JWT, browse plans, subscribe and inspect the account:

   ```powershell
   $base = 'https://localhost:18743'
   $login = Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = 'Bearer ' + $login.token }
   Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
   Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
   ```

   Repeat the POST to confirm it returns the same subscription. A concurrent request can receive 409 while the first is in progress. Use a handle returned by the plans endpoint to try another plan. The demo users, data and claims are recreated when the in-memory host restarts; use a persistent database for durable identities and duplicate protection.

`Maxio:BaseUrl` optionally overrides the SDK's entire API base address; otherwise `Maxio:Subdomain` selects the US server template. Set configuration through user-secrets or the normal .NET configuration providers. The `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` variables are also mapped to the corresponding section keys when those keys are absent. The SDK has US and EU server environments but no sandbox enum; use a sandbox site and sandbox key for testing. Secrets and SDK options are captured at startup: restart after rotation.

The SDK project reference points to the installed plugin on this machine. Elsewhere, set MSBuild property `MaxioSdkPath` (or an environment variable of that name) to the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`; the plugin must be installed on build agents too.

For SQL Server, the catalog migration creates the claim table before the API starts. Claims are inserted before each Maxio write and prevent concurrent requests from sending duplicate writes. When a write's result is uncertain, the service checks Maxio by the stable reference and keeps the claim if the result cannot be established; subsequent requests repeat the lookup without re-sending the write. A 422 subscription response also remains claimed because it may describe an authentication flow. If a claim never resolves, investigate the corresponding reference at Maxio and in `BillingClaims`; remove a claim only after establishing that the provider did not create the resource. Never remove an in-flight claim. The application does not implement 3-D Secure or payment-profile collection.

The reference application's existing JWT signing key is hard-coded in `AuthorizationConstants`; replace its authentication configuration before deploying publicly. The demo credentials above are for local development only.

# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing with Maxio Advanced Billing

Subscriptions run alongside the existing catalog, basket, and orders. Maxio owns billing data; the app stores only ownership-scoped write claims in the existing Identity database. The flow uses invoice collection, not an automatic card charge, and accepts only a plan handle from the caller. One shopper can enroll once per plan; replay returns the existing subscription. Plan changes, cancellation, and payment collection UI are not included.

### Run and verify against the sandbox

1. Install the matching `maxio-advanced-billing` plugin and .NET 10 SDK. The PublicApi project builds the bundled SDK in place; if the plugin is not in the default sibling `marketplace` directory, set the `MaxioSdkProject` environment variable (or MSBuild property) to the absolute path to the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. Run the app with the ASP.NET Core 8 runtime or set `DOTNET_ROLL_FORWARD=Major`.
2. From the repo root, import the sandbox settings into user-secrets (PowerShell). Do not store these values in appsettings or the repository. `Maxio:BaseUrl`, when configured, replaces the SDK base URL, including any path prefix.

   ```powershell
   @{
     'Maxio:ApiKey'              = $env:MAXIO_API_KEY
     'Maxio:Subdomain'           = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```
3. Check the HTTPS dev certificate (`dotnet dev-certs https --check --trust`), set `UseOnlyInMemoryDatabase=true`, and run `dotnet run --project src/PublicApi --launch-profile PublicApi`. Use the HTTPS URL printed by the host; make sure it's in your assigned port block. Open `/swagger` on that URL.
4. Call `POST /api/authenticate` with the seeded sandbox shopper (`demouser@microsoft.com`, `Pass@word1`). In **Authorize**, enter `Bearer <token>`. Call `GET /api/subscription-plans`; in the supplied catalog expect Basic at `2900` and Pro at `29900` USD cents per month. An unauthenticated request returns `401`.
5. Call `POST /api/subscriptions` with `{"productHandle":"eshop-pro"}` or another handle returned by the plans endpoint. Expect `201` with the Maxio subscription ID, plan, price, state and next billing date. Repeat the same request: expect `200` and the same ID. A simultaneous or uncertain operation may return `202 pendingConfirmation` rather than submitting another provider write. An unoffered handle returns `422`.
6. Call `GET /api/my-subscriptions`; check the enrollment appears and the same endpoint under another shopper's token does not return it. Stop the host when finished. Restarting in-memory mode discards both Identity users and write claims; it does not delete sandbox records.

### Deployment notes

- An absent `Maxio` section disables only the subscription endpoints. A partially configured section fails startup. Development/testing requires the provider's site metadata to identify a test site before enrollment. Never use a live key for local testing.
- Apply the `AppIdentityDbContext` migration before rolling out replicas, and use the same durable Identity database across PublicApi instances. Production billing rejects the in-memory provider. Use a protected secret provider for `Maxio:ApiKey` and a private base64-encoded random `Jwt:SigningKey` (at least 32 bytes). Configure the same key on Web if its admin client also needs to issue PublicApi tokens. A development-only key is generated per process if one is not configured. Restart to rotate captured credentials. Remove the sample demo credentials before deploying this reference application.
- A pending claim is reconciled via Maxio reads on enrollment replay or account refresh, never by blindly reissuing a POST. Persistent pending claims should be investigated in Maxio and the Identity database. Do not remove one until you have established that there was no provider-side write and no request is still in flight.


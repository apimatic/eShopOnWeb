# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. Build from the repository root with `dotnet build eShopOnWeb.sln`. The SDK project reference uses the installed Maxio Advanced Billing plugin. On another checkout, set the `MaxioSdkProject` environment variable to the full path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before building.
2. Load the sandbox settings from your environment. This writes to PublicApi's .NET user-secrets store.

   ```powershell
   @{ Maxio = @{
       ApiKey = $env:MAXIO_API_KEY
       Subdomain = $env:MAXIO_SITE_SUBDOMAIN
       ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

3. Start PublicApi from the repository root. Use the HTTPS URL printed by the assigned launch profile.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --no-build --launch-profile PublicApi
   ```

4. Open `/swagger`. Execute `POST /api/authenticate` with the seeded demo shopper (`demouser@microsoft.com`, `Pass@word1`). Paste `Bearer <token>` into **Authorize**.
5. Execute `GET /api/subscription-plans`. Check that Pro is 29900 cents per month and Basic is 2900 cents per month.
6. Execute `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Check the returned plan, price, currency, state and next billing date. Repeat the request and confirm the subscription ID matches. An in-flight enrollment can return `202 Accepted` with a retry interval.
7. Execute `GET /api/my-subscriptions` and confirm it shows one Pro subscription. Subscribe to `basic-plan` to check that a distinct plan can be added to the same account.

## Billing configuration and behavior

| Setting | Purpose |
| --- | --- |
| `Maxio:ApiKey` | API key from `MAXIO_API_KEY` |
| `Maxio:Subdomain` | Site label from `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | Offered catalog family from `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional API base address. When supplied, it takes precedence over the subdomain. |

Development verifies the site is in test mode. The flow offers plans that can be purchased without payment or address capture and enrolls them using invoice remittance. Each shopper can enroll once per plan. Maxio supplies the account's current billing state.

The SQL deployment uses the existing catalog database and the `AddBillingWriteClaims` migration. If a provider response is lost, the API reconciles by reference. A claim whose outcome remains unknown blocks another create for the same record. Account reads and repeated requests reconcile it when Maxio returns the record. An operator can use the site's pending claim reference to investigate an absence before releasing the claim.

An in-memory run loses its claims and seeded Identity accounts on restart. Maxio retains the original subscriptions under their original customer references, so use the same running app for the replay check.


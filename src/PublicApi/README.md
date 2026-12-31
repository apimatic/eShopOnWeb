# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscription billing

1. Build with the .NET 10 SDK and run with the ASP.NET Core 8 runtime. The project references the SDK bundled with the Maxio Advanced Billing plugin. If your plugin is installed elsewhere, set the `MaxioSdkProject` environment variable to the full path of its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.
2. Load the sandbox settings into PublicApi user-secrets if they are not already set. Keep the optional `Maxio:BaseUrl` unset for the sandbox subdomain or configure it with the full override address.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi/PublicApi.csproj

   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` at the HTTPS address from the PublicApi launch output. Send `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In Swagger's **Authorize** dialog, enter `Bearer ` followed by the returned token.
4. Call `GET /api/subscription-plans`. Use a returned handle in `POST /api/subscriptions`, for example `{"planHandle":"eshop-pro"}`. First enrollment returns `201` with the subscription ID, plan, recurring price in cents, currency, state, and next billing timestamp. These card-free subscriptions use Maxio's remittance invoices.
5. Repeat that POST and compare IDs. A replay returns the same subscription with `200` and its current Maxio state. If a `409` reports that the write is awaiting confirmation, repeat the same request to check the outcome. Call `GET /api/my-subscriptions` to see the signed-in account's current subscriptions.

The demo Identity users have stable IDs across local restarts, so a fresh login can recover their subscriptions directly from Maxio. In-memory reservations disappear when the app stops. Deploy with the existing SQL Server Identity database and the `AddBillingReservations` migration to preserve pending reservations across restarts and coordinate writes across API instances. A pending reservation with no Maxio match requires reconciliation before it can be cleared. The sample's built-in users and JWT signing configuration are for local verification.


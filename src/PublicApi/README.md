# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. From the repository root, load the sandbox credentials into the PublicApi user-secrets store and start the API.

   ```powershell
   @{ Maxio = @{
       ApiKey = $env:MAXIO_API_KEY
       Subdomain = $env:MAXIO_SITE_SUBDOMAIN
       ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   }} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. Open Swagger using the HTTPS address printed by PublicApi. In `POST /api/authenticate`, send `{"username":"demouser@microsoft.com","password":"Pass@word1"}` and copy the returned token. In **Authorize**, enter `Bearer ` followed by the token.
3. Call `GET /api/subscription-plans`. The sandbox catalog includes `eshop-pro` at `29900` USD cents per month and `basic-plan` at `2900`.
4. Send `{"planHandle":"eshop-pro"}` to `POST /api/subscriptions`. Expect `201`, an `active` state, the recurring price, and `nextBillingAt`. Send the same request again and expect `200` with the same subscription ID. To try the other plan, send `{"planHandle":"basic-plan"}`.
5. Call `GET /api/my-subscriptions` to confirm the new subscription appears under the signed-in account. Keep the API running throughout the walkthrough. The in-memory identity store recreates demo users on restart, while Maxio retains the sandbox records.

PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` from configuration. Set `Maxio:BaseUrl` to override the base address derived from the subdomain. PublicApi lists unarchived plans from the configured product family that support signup without a card. Maxio invoices the shopper on enrollment and at renewal.

Enrollment allows one subscription per account and plan handle. SQL Server deployments share the enrollment guard through the existing Identity database and its migration. A `409` means an earlier attempt is awaiting confirmation. Retrying looks up its reference in Maxio. If the reference remains missing after a provider failure, investigate the attempt in Maxio before clearing the matching enrollment record in `SubscriptionEnrollments`.


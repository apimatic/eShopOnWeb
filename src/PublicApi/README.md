# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing in the Maxio sandbox

1. Load the supplied Maxio environment variables into the PublicApi user-secrets store. Run these PowerShell commands from the repository root.

   ```powershell
   @{
       Maxio = @{
           ApiKey = $env:MAXIO_API_KEY
           Subdomain = $env:MAXIO_SITE_SUBDOMAIN
           ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
       }
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The optional `Maxio:BaseUrl` setting, also available as `Maxio__BaseUrl`, overrides the subdomain-derived API base address and can include a path prefix.

2. Check the dev certificate, then start PublicApi using its assigned launch profile.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the HTTPS address printed by PublicApi. Execute `POST /api/authenticate` with the seeded shopper `demouser@microsoft.com` and demo password `Pass@word1`. Copy the token from the response and enter `Bearer <token>` in Swagger's **Authorize** dialog.
4. Call `GET /api/subscription-plans`. The sandbox catalog includes Pro (`eshop-pro`, 29900 USD cents per month) and Basic (`basic-plan`, 2900 USD cents per month).
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201 Created` with the subscription ID, plan, recurring price, state, and next billing timestamp. Repeat the same request and expect `200 OK` with the same ID. Submit `basic-plan` to enroll in the other plan.
6. Call `GET /api/my-subscriptions` and confirm the subscriptions appear once each. Repeat with a token for the seeded admin to verify that each shopper sees their own Maxio customer account.

Maxio invoices card-optional signups. Customer and enrollment references are derived from the eShopOnWeb user ID and, for enrollments, the plan handle. Repeating signup for the same account and plan returns the existing subscription. If Maxio is still activating it, the API can return a pending state and a null next billing timestamp. In-memory Identity recreates the demo account IDs at restart. Use a persistent Identity store to preserve account linkage across restarts.


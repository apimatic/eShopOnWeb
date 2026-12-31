# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads the plan catalog and subscription status from Maxio Advanced Billing. The endpoints use the JWT issued by `POST /api/authenticate`.

### Verify with the Maxio sandbox

1. From the repository root, load the sandbox settings into the PublicApi user-secrets store and start the API from its launch profile.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another PowerShell window, authenticate with the seeded shopper and browse the plans. Use the HTTPS address printed by PublicApi if it differs from the example.

   ```powershell
   $api = 'https://localhost:19343/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json `
       -Body (@{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   ```

3. Enroll in a plan and check the account. Repeat the POST in the same run and verify it returns HTTP `200` with the same Maxio subscription ID. The first successful POST returns `201`.

   ```powershell
   $body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions
   ```

   Pro is USD 299.00/month and Basic is USD 29.00/month. The API returns prices in cents, the Maxio subscription state, and the next scheduled billing assessment. Maxio uses manual invoice collection for this cardless enrollment flow. In-memory identity data and enrollment reservations reset when the process stops.

### Deployment and retries

- Configure `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` through the deployment's configuration provider. `Maxio:BaseUrl` optionally overrides the spec's site URL and can include a path prefix.
- Outside Development, configure a private `Jwt:SigningKey` for subscription access. Share it between PublicApi instances and with Web if Web issues JWTs for that API. Apply the `AppIdentityDbContext` migration and use a shared SQL Server identity database for persistent user IDs and enrollment reservations.
- Enrollment is idempotent per Maxio site, shopper, and plan handle. Maxio supplies current subscription details on every account read and enrollment replay. If Maxio has yet to confirm an attempted write, retries look up the subscription by reference. When the outcome stays unresolved, use the site ID and reference in `SubscriptionEnrollments` to reconcile in Maxio before releasing the reservation.


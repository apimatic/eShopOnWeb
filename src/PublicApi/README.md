# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions

The JWT-protected subscription endpoints use Maxio Advanced Billing as the source of truth. `GET /api/subscription-plans` lists non-archived products in the configured family; `POST /api/subscriptions` accepts `{"planHandle":"..."}`; `GET /api/my-subscriptions` returns the caller's subscriptions. Prices are integer cents in the returned currency. `nextBillingDate` is the end of the current recurring period; `nextAssessmentAt` can differ when a payment is retried. Signup uses invoice/remittance collection and does not collect a card. Plans requiring a payment method are not supported by this flow.

### Local sandbox setup and verification (PowerShell)

1. Set the supplied sandbox environment variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY` and `MAXIO_ENVIRONMENT` (US or EU). Load the first three into the PublicApi user-secrets store, outside the repository:

   ```powershell
   dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

   The settings are `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`. The override is the API base address; when absent, the US/EU server in the bundled specification is derived from the subdomain. Set an override with the standard `Maxio__BaseUrl` environment variable or in user-secrets. User-secrets load automatically in Development. Check that the target Maxio site is a test site before testing.

2. Start PublicApi from the repository root:

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet dev-certs https --check --trust
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell window, authenticate and browse the plans:

   ```powershell
   $api = 'https://localhost:57543/api'
   $login = Invoke-RestMethod -Method Post "$api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = 'Bearer ' + $login.token }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   ```

4. Pick a returned handle, subscribe, repeat the POST and list the account. Repeating the same signup returns the existing subscription, including its Maxio state and billing date:

   ```powershell
   $body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod -Method Post "$api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod -Method Post "$api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

For a different catalog, use one of its returned handles. The in-memory databases lose identity IDs and signup reservations on restart; use persistent identity and catalog databases for real deployments. The catalog migration creates `SubscriptionAttempts` and is applied by the existing catalog migration startup. All application instances must use the same persistent catalog database.

### Duplicate prevention and operations

Maxio customer references uniquely identify the local user. Each user, site, family and plan has a deterministic subscription reference and a unique database reservation written before the Maxio create call. The API checks Maxio for that reference on retry. When Maxio cannot confirm a previous attempt, the API returns 409 rather than risk a duplicate. An operator can find the reference using the user ID, site, family and plan recorded in `SubscriptionAttempts`, reconcile it in Maxio, and only remove the reservation if they have established that no create is still in flight and no subscription exists. Reservations are retained after every failed create response, including 422, because Maxio documents post-authentication flows for that status. A repeated signup for a canceled or expired subscription returns that subscription; resubscription/reactivation is not implemented. Do not clear reservations or use the in-memory provider in a persistent deployment.

This reference application has a hard-coded JWT signing key and seeded demo passwords. Replace its authentication configuration and demo credentials before exposing it in a real deployment.


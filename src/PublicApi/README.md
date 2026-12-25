# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

# Maxio subscriptions

The JWT-protected PublicApi offers `GET /api/subscription-plans`, `POST /api/subscriptions` with `{ "planHandle": "..." }`, and `GET /api/my-subscriptions`. Plans are read from the configured Maxio product family, including all pages. Prices are in cents and currency is the Maxio site currency. Subscription prices and dates come from Maxio, which remains the system of record. `nextBillingDate` is the end of the current billing period; `nextAssessmentAt` can differ when a payment is retried.

The no-card enrollment uses `remittance` on relationship-invoicing sites and `invoice` on legacy sites. This creates an invoice obligation; an active subscription does not mean the invoice has been paid. Plans requiring a payment method cannot be purchased through these endpoints. Identity currently has no first/last name, so new Maxio customers use the account email as first name and `Customer` as last name.

## Configuration

Set the `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` configuration keys. The corresponding `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` environment variables are also mapped to those keys. `Maxio:BaseUrl`, when set, overrides the derived `https://{site}.chargify.com` address; use HTTPS to protect credentials. Never commit credentials. For a development sandbox, load user-secrets from the environment:

```powershell
dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

## Verify locally

From the repository root, with the sandbox credentials available and the development certificate trusted:

1. Run `dotnet build src/PublicApi` and `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionTests`.
2. In a terminal, run `$env:UseOnlyInMemoryDatabase='true'; $env:ASPNETCORE_ENVIRONMENT='Development'; $env:DOTNET_ROLL_FORWARD='Major'; dotnet run --project src/PublicApi --no-launch-profile --urls https://localhost:57683`. Use a port in your assigned block if different.
3. In another PowerShell terminal, authenticate and list plans:

   ```powershell
   $url = 'https://localhost:57683'
   $auth = Invoke-RestMethod "$url/api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   Invoke-RestMethod "$url/api/subscription-plans" -Headers $headers
   ```

4. Subscribe using a returned handle and inspect the account:

   ```powershell
   $body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$url/api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
   Invoke-RestMethod "$url/api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
   Invoke-RestMethod "$url/api/my-subscriptions" -Headers $headers
   ```

   Both POSTs should return the same subscription ID. The subscribe call creates a real subscription and invoice on the configured sandbox. In-memory Identity and enrollment reservations disappear on restart, including the seeded users' IDs; use persistent SQL Server for durable identity and duplicate prevention across restarts.

## Enrollment recovery and deployment

There is at most one enrollment per Identity user, site, and plan handle, including canceled subscriptions. A unique SQL reservation is committed before issuing the Maxio create request, and its deterministic reference is used for subsequent lookups. Requests for different plans are separate enrollments. If Maxio's response is lost, a retry returns the subscription when lookup finds it; otherwise it returns 409 and never issues a second create. The same pending state can result from a process stopping before the request or a rejected request. An operator must investigate Maxio using the reference in `SubscriptionEnrollments` (which also records user ID, plan and creation time). Only after establishing that no create can still complete and no subscription exists should the operator remove that reservation to allow another attempt. A 502/504 after attempting enrollment is therefore not proof that enrollment failed. Do not automatically retry non-idempotent Maxio POSTs.

SQL-backed installations apply the Identity migration at startup. All application instances must share the Identity database and configuration. In-memory storage is for local demonstrations only. Store production credentials in a managed secret provider. Outside Development, configure `Jwt:SigningKey` with a random secret of at least 32 UTF-8 bytes; token issuers and PublicApi must share it. The known reference-app key is accepted only in Development, and demo users are seeded only in Development. Remove any demo users already present in a persistent database. Existing dependencies report known vulnerabilities and must be updated before production deployment.

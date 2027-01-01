# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The subscription endpoints use Maxio Advanced Billing as the source of truth. They are separate from basket checkout and require a PublicApi JWT. Plans come from the configured product family. Signup uses **remittance**, so Maxio invoices the customer instead of automatically charging a payment method. Plans requiring a payment method cannot be enrolled through these endpoints. Prices are in cents; the currency returned is the site's primary currency.

### Run and verify on this machine

The sandbox values supplied in `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` have been copied to the PublicApi user-secrets store. To repeat setup in another clone, run:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' "$env:MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Optionally configure `Maxio:BaseUrl` to use a different API base address verbatim, including any path prefix. Otherwise the HTTPS address is derived from `Maxio:Subdomain`. User-secrets are loaded in Development. For deployed environments provide the same `Maxio:` keys through a secret store or configuration environment variables such as `Maxio__ApiKey`.

In one PowerShell terminal, from the repository root:

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another terminal:

```powershell
$api = 'https://localhost:21643'
$login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
```

The enrollment response and account list include the plan, price, state, next scheduled billing date and payment collection method. Repeat the POST: it returns the same subscription. `basic-plan` is another sandbox option. A 401 means a bearer token is missing or invalid. Test subscriptions and invoices remain in the Maxio sandbox.

### Operation and safety

The application reserves one enrollment per site, user and product before sending a create request. Repeated requests use the stored Maxio subscription reference; a timeout or duplicate response never triggers an unguarded second create. A 409 means the saved request could not yet be reconciled. An operator can locate its `Reference` in the identity database's `SubscriptionEnrollments` table and look it up in Maxio. Establish the outcome before taking corrective action; a missing lookup alone does not prove that a timed-out request was never processed. Reservations intentionally survive failures and are not reset automatically, even after Maxio's 60-minute duplicate prevention window. A canceled subscription remains associated with its original enrollment; reactivation and replacement are not implemented.

The local in-memory database is for development only: it loses users and enrollment reservations on restart. Use a persistent shared SQL Server identity database and the included identity migration in deployments. Do not run more than one PublicApi instance per Maxio site without a shared cross-instance request limiter; the built-in four-request limit is per process. Changes to a subscription are read from Maxio on subsequent requests. These endpoints are not an entitlement cache.

Outside Development, configure the same strong `Authentication:JwtSigningKey` (at least 32 UTF-8 bytes) for both PublicApi and Web through a secret store; the reference app's hard-coded development key must not be used. New demo users are seeded only in Development or Docker environments; remove any existing demo accounts from a deployed database. The reference app's existing dependency vulnerability warnings and other deployment security configuration still require review before production use.


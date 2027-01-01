# Public API and subscriptions

The PublicApi exposes JWT-authenticated subscription endpoints alongside the existing commerce endpoints. Maxio is the source of truth for plans and subscription state. Subscribing creates a Maxio invoice-based subscription: on relationship-invoicing sites the collection method is `remittance`, and on legacy sites it is `invoice`. Payment is not collected automatically. The plan response shows this choice, recurring price, trial and initial-charge fields, taxability, and whether a payment method is required. Products whose configuration requires more information may be rejected by Maxio.

## Verify locally (PowerShell)

The sandbox credentials must be present in `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY`. The `MAXIO_ENVIRONMENT` value supplied with this sandbox identifies its region; direct API requests use the configured subdomain. These commands load the settings into the PublicApi .NET user-secrets store, outside the repository:

```powershell
$settings = @{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
}
$settings | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi/PublicApi.csproj | Out-Null
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet dev-certs https --check --trust
dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
```

In another PowerShell window, obtain the PublicApi token and exercise the flow:

```powershell
$api = 'https://localhost:22063/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' `
  -Body (@{ username='demouser@microsoft.com'; password='Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = 'Bearer ' + $login.token }
Invoke-RestMethod "$api/subscription-plans" -Headers $headers
Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' `
  -Body '{"planHandle":"eshop-pro"}'
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
# Repeat the same POST: it returns the same subscription, or 202 while reconciliation is pending.
Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' `
  -Body '{"planHandle":"eshop-pro"}'
```

For the alternate seeded plan use `basic-plan`. An unauthenticated request returns 401. A plan outside the configured family returns 404. Other users see only their own subscriptions. Prices are in the site's primary currency and minor units. `nextBillingDate` is Maxio's current period end, not a prediction that payment will succeed.

The in-memory database is for local verification only. It loses users and enrollment reservations on restart, and seeded user IDs change; restarting can therefore create another Maxio customer and subscription for the same demo login. Keep the process running throughout verification. Stop it before restarting with another build.

## Configuration and operations

Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` through .NET configuration. When supplied, `BaseUrl` is the direct API base, including any path prefix; otherwise the subdomain determines the direct Maxio URL. The API key is sent with direct Basic authentication. Use HTTPS except for loopback test servers. Do not commit credentials. Set `Jwt:SigningKey` to a strong, secret value of at least 32 UTF-8 bytes in non-development environments, and configure the same signing key for any host issuing tokens to this API. Tokens used for subscriptions must contain the user ID claim issued by the current authenticate endpoint. The example JWT key is allowed only in Development and Testing.

Use a durable Identity SQL Server database and apply the included Identity migrations before production traffic. Both hosts automatically migrate it on startup. The example demo users are seeded only in Development and Testing; remove or secure any previously seeded demo accounts in existing production databases. The upstream reference application and its dependencies require their own production security review.

A unique enrollment reservation is stored before each Maxio subscription creation. The reservation reference is also sent as Maxio's `uniqueness_token`. The key is scoped to site, family, user ID, and plan, so repeating a signup for that combination returns the existing subscription. It does not provide resubscription or plan-change operations. A 202 means the remote result is not yet confirmed; retrying reads Maxio by the saved reference and never blindly repeats the creation. A 422 or later 409 can require operator review. Operators can find the `SubscriptionEnrollments` row by `UserId`, `PlanHandle`, `ProductFamilyHandle`, `SiteKey`, and `CreatedAt`, then look up its `Reference` in Maxio and investigate the original outcome. Never delete a reservation merely because a lookup is empty: the original request may have completed or still be processing. Resolve the Maxio outcome before any manually authorized recovery.

A single process limits Maxio traffic to four concurrent calls and pauses requests for two minutes after a 429. Coordinate the total site-wide request budget when running multiple instances or other integrations. A 503 includes `Retry-After`; callers should back off. POST requests are not automatically retried after uncertain outcomes. Subscription data is fetched from Maxio on demand; no webhook or local entitlement cache is included.

Maxio API references: [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [create subscription](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention), and [error handling](https://ahshaikh.mintlify.app/about-the-api/error-handling).

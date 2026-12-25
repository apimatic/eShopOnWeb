# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The subscription endpoints use the Maxio Advanced Billing contract in `maxio-spec/maxio`. They are independent of the basket and order checkout. All three require a PublicApi bearer token. `GET /api/subscription-plans` lists unarchived products in the configured family, including their default price, currency, billing interval, payment-method requirement and collection method. `POST /api/subscriptions` takes `planHandle`, `firstName` and `lastName`; the email and identity come from the signed-in account. `GET /api/my-subscriptions` reads that customer's current subscriptions from Maxio.

This flow uses invoice collection (`remittance` on Relationship Invoicing sites, `invoice` on legacy sites). A subscription is a real recurring charge even though no card is collected. Plans that require a payment profile cannot be purchased here. Maxio's subscription price and state are authoritative; the displayed plan price is the site's default currency price. The next billing date is Maxio's `current_period_ends_at`.

### Local sandbox verification (PowerShell)

1. Set `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` in your environment. Load them into the PublicApi user-secrets store (outside the repository):

   ```powershell
   dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

   These environment variables also override the corresponding `Maxio:` configuration values directly. The default server is the US `{subdomain}.chargify.com` server from the specification. Set the optional `Maxio:BaseUrl` configuration key (environment variable `Maxio__BaseUrl`) to the complete API base address for another environment or a test server; it takes precedence over the derived server. `MAXIO_ENVIRONMENT` identifies the supplied environment but is not a base URL. Use a sandbox site for this verification.

2. From the repository root, start PublicApi in a terminal and leave it running:

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet dev-certs https --check --trust
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell terminal, authenticate and list plans. The demo account is seeded in Development only:

   ```powershell
   $base = 'https://localhost:57803/api'
   $login = Invoke-RestMethod "$base/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$base/subscription-plans" -Headers $headers
   ```

4. Subscribe, repeat the request to check idempotency, then read the account's subscriptions:

   ```powershell
   $body = @{ planHandle = 'eshop-pro'; firstName = 'Demo'; lastName = 'User' } | ConvertTo-Json
   Invoke-RestMethod "$base/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$base/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$base/my-subscriptions" -Headers $headers
   ```

   Substitute a handle returned by the plans endpoint when using another catalog. Both POSTs return the same subscription ID. An unauthenticated request returns 401. Stop the host with Ctrl+C when finished.

### Deployment and recovery

Use a persistent shared SQL Server Identity database and apply the Identity migrations. The unique `(UserId, ProductHandle)` reservation permits one enrollment per user and plan, including after cancellation; repeated requests return the existing subscription. The reservation is committed before a single Maxio create request. A timeout, lost response, crash, or rejected create is never blindly retried. Subsequent requests look up the stored subscription reference at Maxio and return it if found; otherwise they return HTTP 202 for reconciliation. An operator must investigate the reservation in `SubscriptionEnrollments` and Maxio using its `Reference`. Only after confirming no request is in flight and no subscription exists should an operator remove that reservation to permit a new attempt. Preserve the Identity database across deployments and do not share it between different Maxio sites. The in-memory database is for local demos only: it loses both users and reservations on restart, so it cannot provide cross-restart idempotency or account history.

Set a private, high-entropy `Jwt:Key` of at least 32 UTF-8 bytes in the PublicApi configuration and use the same key in Web if it issues API tokens. Outside Development/Testing the API refuses to start with the reference app's public demo signing key. Development retains the reference demo key and passwords for local testing only. Demo users are no longer seeded outside Development; remove any previously seeded demo accounts from deployed databases. Configure TLS, persistent storage, and appropriate access controls for both the identity database and Maxio credentials.


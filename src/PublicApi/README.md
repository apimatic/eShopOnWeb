# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The three subscription endpoints require a PublicApi bearer token. Prices are in the site's primary currency and in cents. Enrollment uses Maxio's invoice/remittance collection, so a customer without a card can subscribe; the invoice still needs to be paid. `nextBillingDate` is the end of the current billing period. Payment-required products are listed but cannot be enrolled through this flow.

### Run and verify (PowerShell)

1. Set the sandbox environment variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY`, then load them into the PublicApi user-secrets store:

   ```powershell
   dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
   ```

   `Maxio:BaseUrl` is an optional API base override; otherwise the configured subdomain is used. Do not put credentials in repository files.

2. Start PublicApi in Development. On this machine, in-memory storage and runtime roll-forward avoid the missing SQL Server and .NET 8 runtime:

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $apiPort = [int]$env:APP_PORT_BLOCK_BASE + 3
   dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:$apiPort"
   ```

   Use a trusted HTTPS development certificate (`dotnet dev-certs https --check --trust`).

3. In another terminal, authenticate, list plans, subscribe, and inspect the account. Pick a returned handle; the sandbox's Pro plan is shown here.

   ```powershell
   $apiPort = [int]$env:APP_PORT_BLOCK_BASE + 3
   $api = "https://localhost:$apiPort/api"
   $login = Invoke-RestMethod -Method Post "$api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   Invoke-RestMethod -Method Post "$api/subscriptions" -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro","firstName":"Demo","lastName":"User"}'
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

   Repeat the POST: it returns the same subscription for that user and plan. The response includes plan, recurring price, state, collection method and next billing date. A `202` means the outcome is still being reconciled; check the account and do not create a replacement manually.

4. Run the isolated regression test with `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionFlowTests`. It uses a fake Maxio service and exercises concurrent requests, account isolation and an uncertain create.

The in-memory database recreates both users and enrollment claims on restart, while the sandbox retains its customers and subscriptions. Use a persistent identity database for durable identity and duplicate protection. The identity migration creates the enrollment claim table. In a multi-instance deployment all instances must use the same database.

### Operations

Maxio is authoritative for customers, subscriptions and their current state. Each user has a unique Maxio customer reference. Each user/plan has a durable enrollment claim with a Maxio subscription reference and duplicate-prevention token. A claim is recorded before the create call; subsequent calls look up that reference and never issue another create when the result is unknown. If an enrollment remains pending, an operator must reconcile its stored reference with Maxio (and Maxio support if necessary) before deciding whether a new attempt is safe. A claim also prevents re-enrolling the same plan after cancellation; handle that lifecycle explicitly before clearing it. The per-process Maxio call limit is four; coordinate that limit across instances sharing a site. Maxio can reject duplicate tokens for 60 minutes, and a duplicate response alone does not prove success: [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention), [find subscription](https://ahshaikh.mintlify.app/api-reference/subscriptions/find-subscription).

Outside Development, configure the same strong `Jwt:Key` for the Web token issuer and PublicApi validator via a secret provider. PublicApi does not create demo accounts outside Development. Existing sample credentials, previously seeded accounts, package advisories, and the rest of the reference app must also be addressed before production use.


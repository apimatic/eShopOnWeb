# Maxio subscriptions

PublicApi exposes JWT-protected `GET /api/subscription-plans`, `POST /api/subscriptions` and `GET /api/my-subscriptions`. The caller's identity comes from the token. Products are read from the configured family; the subscription and its current status are read from Maxio. Prices are in the site's currency, in cents. The plans response shows whether a payment method is required and the collection method that will be used.

For no-card signups the integration uses `remittance` on Relationship Invoicing sites and `invoice` on legacy sites. These methods create an amount owed; an active subscription does **not** mean payment was collected. The response includes `paymentCollectionMethod` and `balanceInCents`. Plans requiring a payment profile cannot be purchased by this flow.

## Run and verify in the sandbox

The PublicApi user-secrets store has been populated from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` on this machine. For another environment, put those values into the PublicApi user-secrets store or supply the environment variables. The corresponding section keys are `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle`. `Maxio:BaseUrl` optionally overrides the full API base address (use it for a different Maxio hosting region); set it using user-secrets or `Maxio__BaseUrl`. Without it, the OpenAPI US site template is used. Select a sandbox site for testing. `MAXIO_ENVIRONMENT` is not used to construct an API URL.

In PowerShell, from the repository root:

1. Start PublicApi, using its assigned development ports:

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet dev-certs https --check --trust
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another PowerShell window authenticate and list the plans:

   ```powershell
   $api = 'https://localhost:57763'
   $login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
   ```

3. Subscribe, using a handle from that list, then read the account:

   ```powershell
   Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
   ```

   The response shows the plan, recurring price, currency, state, next billing date, collection method and outstanding balance. Repeat the POST to see the same subscription. A `202` means creation has not been confirmed; repeat the same POST to reconcile it. A `422` means the plan requires a payment profile or Maxio rejected the enrollment; the response explains which. Investigate a Maxio rejection before retrying. An invalid or out-of-family handle returns `404`. Requests without a bearer token return `401`.

4. Stop the host with Ctrl+C. Tests can be run with `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionFlowTests`.

## Operation and recovery

One enrollment is allowed per user, site, family and product handle, including after cancellation; a repeated POST returns that subscription rather than starting another. This guard applies to enrollments made through this integration. Maxio's customer reference is unique per eShop identity. Identity IDs, site URL, family and product handles must remain stable. Identity's seeded in-memory IDs change on restart.

The SQL-backed catalog database holds a durable enrollment reservation with a unique primary key, committed before the Maxio create call. The included migration is applied by the existing catalog startup migration. All API instances must share this database. In-memory mode is for local demonstration only: it loses users and reservations at restart and cannot provide durable idempotency across runs or processes.

A timeout, disconnect or crash after reservation can leave an unknown outcome. The service looks up the recorded Maxio subscription reference on retries and never repeats an uncertain create. If it stays pending, an operator must inspect the reservation's `Reference` in `SubscriptionEnrollments` and reconcile it with Maxio. A crash before dispatch can also leave a reservation with no remote subscription. Only after confirming that no request remains in flight and no subscription exists should an operator remove that reservation to allow another attempt. A rejected reservation likewise requires investigation before removal. Do not clear reservations automatically.

Outside development, configure a private `Jwt:SigningKey` (at least 32 UTF-8 bytes) consistently in PublicApi and Web if both issue tokens, for example through `Jwt__SigningKey`. The public development key is rejected outside development. The reference app's development credentials and in-memory database are not production identity infrastructure. Configure real identity, persistent SQL Server and protected secrets for deployment.

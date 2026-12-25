# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Subscriptions are separate from basket checkout. PublicApi reads plans, enrolls shoppers, and reads their subscription state from Maxio Advanced Billing using the checked-in [OpenAPI spec](../../maxio-spec/maxio/openapi.yaml). No cards are collected by eShopOnWeb: signup creates an invoiced subscription (`remittance` for Relationship Invoicing sites, `invoice` for legacy sites). Payment settlement, plan changes, cancellation, and metered usage are outside these endpoints.

### Configure and verify locally

1. On a fresh machine, load the sandbox values into **PublicApi user-secrets** (PowerShell, from the repository root). If they are already loaded, skip this step.

   ```powershell
   @{
     'Maxio:ApiKey'              = $env:MAXIO_API_KEY
     'Maxio:Subdomain'           = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi/PublicApi.csproj | Out-Null
   ```

   `Maxio:BaseUrl` is an optional trusted API base address override, including any path prefix. When omitted, PublicApi uses `https://{Subdomain}.chargify.com` as specified by Maxio. The environment label is not part of the API address; Development checks Maxio's `site.test` flag before using the site. Missing billing configuration leaves the rest of the API usable.

2. Check the HTTPS development certificate (`dotnet dev-certs https --check --trust`). Then start only PublicApi (Git Bash; replace the port if not using the supplied port block):

   ```bash
   UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development DOTNET_ROLL_FORWARD=Major \
     dotnet run --project src/PublicApi --no-launch-profile -- --urls "https://localhost:$((APP_PORT_BLOCK_BASE + 3))"
   ```

3. Open `/swagger` on that HTTPS address. `POST /api/authenticate` with the local sample account (`demouser@microsoft.com` / `Pass@word1`). In **Authorize**, enter `Bearer ` followed by the returned token. Storefront cookies and tokens issued before this change do not identify a billing account; obtain a fresh token.
4. Call `GET /api/subscription-plans`. It lists the available cardless plans in the configured family with price in cents, currency, and billing interval. On the demo catalog, `eshop-pro` is 29900 USD cents/month and `basic-plan` is 2900 USD cents/month.
5. Call `POST /api/subscriptions` with `{"productHandle":"eshop-pro","firstName":"Sandbox","lastName":"Shopper"}`. Use the handle returned in step 4 if verifying another catalog. Maxio requires billing names for new customers; the account email and stable identity come from the signed-in user, not the request. Expect `201` with Maxio's subscription ID, plan, recurring price, state, and `nextBillingDate` (Maxio's next assessment, which may also be a payment retry). Repeat the same request: expect `200` with the same ID. An overlapping request may receive `409` while the first is still being confirmed.
6. Call `GET /api/my-subscriptions`. Verify a single entry for that plan. An account without a Maxio customer gets `[]`. You can repeat with the other plan to verify a second subscription for the same customer.

Run the isolated HTTP contract/flow tests with `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionFlowTests`.

### Deployment and reconciliation

Use the existing SQL Server catalog and Identity databases for deployed environments, apply the `AddSubscriptionEnrollments` catalog migration, and share those databases across API replicas. The in-memory mode is only for single-process demos: both its enrollment reservations and the seeded Identity user IDs are lost on restart, even though the sandbox records remain in Maxio. Deploy with a randomly generated private `Authentication:JwtSigningKey` (at least 32 bytes; use the same key in Web if it issues bearer tokens for PublicApi). Reset the sample accounts' publicly documented credentials (or disable sample account seeding and remove the accounts) before exposing the app.

The app allows one signup per user and plan handle. Maxio enforces unique customer references. Subscription reference lookup is available but its uniqueness is not guaranteed by the spec, so the app writes a unique enrollment reservation **before** sending the subscription POST. After an uncertain result it rechecks Maxio, but never sends a second POST just because lookup returns 404. If the result remains unresolved, operators can look up the reservation ID (the Maxio subscription reference) in Maxio. Only clear a reservation after confirming with Maxio that the original request did not and cannot create a subscription. A cancelled subscription still counts as the original enrollment for that handle; reactivation is managed in Maxio.


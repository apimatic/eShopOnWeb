# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

These endpoints are independent of the basket and order flow. They require a fresh PublicApi JWT; the Web storefront cookie and tokens issued before the user-ID claim was added do not work here.

### Verify in the sandbox

1. From the repository root, load the supplied **sandbox** settings into PublicApi user-secrets. In PowerShell:

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The vendored [Maxio OpenAPI spec](../../maxio-spec/maxio/openapi.yaml) defines the default server (`https://{site}.chargify.com`) and HTTP Basic authentication. Set `Maxio:BaseUrl` only to override that server; the configured path prefix is preserved. Use HTTPS for external servers (loopback HTTP is allowed for local testing). The sandbox uses the same server template as a live site; use the credentials for your sandbox site.
2. Run `dotnet dev-certs https --check --trust`, then launch PublicApi:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

   Use the HTTPS address printed at startup and make sure it is within your assigned ports. Open `/swagger` on that address.
3. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In Swagger, select **Authorize** and enter `Bearer <token>` using the returned token. With no token, the subscription routes return `401`.
4. Call `GET /api/subscription-plans`. Pick a returned `handle` (for example, `eshop-pro` or `basic-plan`) and send `{"planHandle":"eshop-pro"}` to `POST /api/subscriptions`. The first successful enrollment returns `201` with the Maxio subscription ID, recurring price in cents and currency, state, and `nextBillingAt`. No card data is needed for these plans; Maxio bills by invoice. Prices and terms come from Maxio, not the request.
5. Repeat the same POST and confirm `200` with the same ID. While an enrollment is still in flight, a concurrent request can return `409`; check `GET /api/my-subscriptions` or repeat once the first request finishes. `GET /api/my-subscriptions` reads live Maxio state and only lists subscriptions linked to the signed-in user. Sign in as the demo admin to verify that the shopper's enrollment is not visible there.

### Operational behavior

- One enrollment per user and plan, including replay after cancellation. This API does not implement re-enrollment, plan changes, payment collection, or metered usage reporting.
- The immutable Identity user ID determines the Maxio customer reference. Maxio enforces customer reference uniqueness. The app uses the account email and placeholder names (`eShop Shopper`) because the Identity model has no name fields.
- The Maxio contract does not promise atomic idempotency for subscription creation. Before sending the create request, PublicApi inserts a unique reservation in the existing catalog database. The reservation is a write guard, not a billing record; the subscription is always read from Maxio. If a write has an uncertain outcome, later requests look up the reference instead of sending another write. If it still cannot be found, investigate the Maxio site and confirm no write is pending or committed before manually removing the corresponding `EnrollmentReservations` row. Do not expire or clear these rows on a timer.
- For deployments, use the existing SQL Server provider and apply the catalog migration; all PublicApi instances must share the same database. In-memory mode is for single-process development only: the reservations and seeded Identity users disappear on restart, but the sandbox subscriptions do not.
- Outside Development, configuring Maxio requires a private `Authentication:JwtSigningKey` of at least 32 bytes. Use the same signing key in the Web host if it issues JWTs for PublicApi. Disable sample user seeding (`SeedDemoUsers=false`) on both hosts and remove previously seeded demo accounts before deploying.

Run the automated subscription contract tests with `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionEndpointsTests`.


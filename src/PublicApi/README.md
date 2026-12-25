# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

These JWT-protected endpoints run on **PublicApi**, separately from the storefront cookie session and basket/order checkout. Maxio owns the product catalog, customer records, invoices and subscription state. The checked-in [`maxio-spec/maxio/openapi.yaml`](../../maxio-spec/maxio/openapi.yaml) defines the outbound contract.

### Verify on a sandbox

1. With the sandbox environment variables set, load local user secrets from a shell (do not put the values in a repository file):

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

   The API URL defaults to the OpenAPI server `https://{site}.chargify.com`. Set `Maxio:BaseUrl` only to override it; an override can include a path prefix. The site is chosen by the subdomain or override, not by `MAXIO_ENVIRONMENT`. Point to a **test site** for development.

2. Check the HTTPS certificate and run PublicApi with its assigned ports:

   ```bash
   dotnet dev-certs https --check --trust
   DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open the HTTPS `/swagger` URL shown by the API. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}` in the local demo only. In Swagger **Authorize**, enter `Bearer ` followed by the returned `token`.
4. Call `GET /api/subscription-plans`. Pick a plan by `handle`, such as `eshop-pro` or `basic-plan` on the seeded sandbox. The results show recurring price in cents, site currency, and billing interval. Archived products and products requiring a card are excluded.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201`, the plan name and handle, the subscribed price and currency, Maxio state, and `nextBillingDate` (Maxio's next assessment, nullable). Repeat the request: expect `200` with the same subscription ID and no second enrollment. Call `GET /api/my-subscriptions` to see your subscription in the configured family. A different shopper must not see it.

### Enrollment and deployment notes

- Signup uses Maxio's invoice-based collection (`remittance` on Relationship Invoicing sites, `invoice` on legacy sites). It does not capture a card, mark an invoice paid, or grant storefront entitlements. For a new customer, the API passes the authenticated account's email to Maxio with the required placeholder names; it never accepts a shopper ID or email from the request body.
- A stable Maxio customer reference is derived from the Identity user ID. Signup reuses that customer or creates it inline, and is idempotent per shopper and plan handle. The same handle replays the original subscription even if its state changes; a different plan can be enrolled separately. This API does not implement cancellation, resubscribe, or plan changes.
- The existing Identity database stores the enrollment reservation, not billing state. The Identity migration adds `SubscriptionEnrollments`; use persistent SQL Server for durable reservations and shared Identity IDs across hosts. In-memory mode is for local testing only; restarting it drops both reservations and demo users' IDs, not the Maxio records.
- If an outbound create has an uncertain result, a same-plan retry reconciles by Maxio reference without sending another create. If still unresolved it returns `503`. An operator should investigate the attempt in Maxio and verify that no create took effect or remains in flight before clearing its reservation. The key is the Maxio site ID followed by `:` and the subscription reference; the reference starts with `eshop-sub-` and uses the lowercase SHA-256 hex of `<customer reference>:<plan handle>`. The customer reference is `eshop-user-` followed by the lowercase SHA-256 hex of the Identity user ID. Both hashes use UTF-8.
- With billing enabled, set a private `Authentication:JwtSigningKey` (at least 32 bytes; use a random secret) outside the repository for deployments. Use the same key on Web if it issues tokens for PublicApi. A standalone Development PublicApi can instead use its ephemeral key; its tokens expire on restart. Set `SeedDemoUsers=false` on deployed hosts and remove any demo accounts already in the database. Configure Maxio and JWT secrets using your deployment's secure configuration provider.


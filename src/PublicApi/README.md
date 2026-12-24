# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Cardless subscription billing

The JWT-authenticated subscription endpoints use Maxio Advanced Billing independently of the basket and orders. Configure a **test site with Relationship Invoicing**. Signup uses `remittance`: Maxio issues invoices, not automatic card charges. No payment credentials are collected.

| PublicApi configuration | Environment fallback |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional absolute override, including any path prefix (`Maxio__BaseUrl` in the environment). Use HTTPS; loopback HTTP is supported for tests. |

Use PublicApi user-secrets for development. Never put site credentials into application files. The OpenAPI server is `https://{site}.chargify.com`; test mode is a property of the site, not a separate server selected by `MAXIO_ENVIRONMENT`. Only set an override for a trusted server: it receives Basic authentication.

### Verify from the repository root (PowerShell)

1. Run `$env:UseOnlyInMemoryDatabase='true'; $env:DOTNET_ROLL_FORWARD='Major'; dotnet run --project src/PublicApi --launch-profile PublicApi`. Use a trusted HTTPS development certificate.
2. In another terminal, authenticate and list eligible plans:

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{Authorization = "Bearer $($auth.token)"}
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Pick a handle from that list. The first POST **creates a real sandbox enrollment** (`201`); repeat it to get the same subscription (`200`). The account read returns live state, currency, recurring price in cents and `nextBillingDate` (Maxio's nullable `next_assessment_at`).

   ```powershell
   $body = @{productHandle = (Read-Host 'Plan handle')} | ConvertTo-Json
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

### Ownership and retry policy

- Authenticate again after upgrading: newly issued JWTs identify the Identity user by immutable ID. Email comes from Identity. Identity has no first/last name, so new customers use the display label `eShop Shopper`. Lookups use a unique `eshop-{userId}` customer reference, never a submitted email or customer ID.
- The configured family is paged by handle. Only unarchived products with a handle that do not require a card are offered. A shopper can enroll once per plan. Repeat submissions return the existing state, not a reactivation or plan change.
- `SubscriptionEnrollments` in the Identity database reserves the outbound subscription reference **before** sending a write. It contains no prices or billing state. The existing SQL startup migration applies the table. For multiple instances use the same persistent Identity database. In-memory restarts lose both the reservations and the generated demo user IDs; they do not reset Maxio.
- A definite rejection releases the reservation. A lost response may mean the invoice was issued. Retries read Maxio before writing; if the result cannot be confirmed, the API returns `409` instead of risking another invoice. For a persistent `409`, reconcile the reservation's `Reference` against Maxio (`GET /subscriptions/lookup.json?reference=...`) and customer history. Only clear a reservation after confirming no enrollment was created or remains in flight.
- `dotnet test tests/PublicApiIntegrationTests` exercises the routes with an isolated HTTP handler, not the sandbox.

